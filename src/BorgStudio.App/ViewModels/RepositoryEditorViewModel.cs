using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using BorgStudio.App.Resources;
using BorgStudio.App.Services;
using BorgStudio.Core.Backups;
using BorgStudio.Core.Borg;
using BorgStudio.Core.Progress;
using BorgStudio.Core.Repositories;
using BorgStudio.Core.Secrets;
using BorgStudio.Core.Security;
using BorgStudio.Core.Ssh;
using BorgStudio.Plugins;
using BorgStudio.Providers.Server;
using BorgStudio.Providers.Usb;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BorgStudio.App.ViewModels;

public sealed record RepositoryEditorResult(RepositoryConfig Repository, bool Created);

/// <summary>How BorgStudio logs in to an SSH repository.</summary>
public enum SshKeyChoice
{
    /// <summary>Editing: keep the current key.</summary>
    Keep,

    /// <summary>Create a key for this repository and install it with the server password.</summary>
    Generate,

    /// <summary>Use a key from BorgStudio's key list (the vault).</summary>
    Existing,
}

/// <summary>
/// Adds a repository (pick a provider, then connect an existing or create a new one) or edits an existing one.
/// Adding only succeeds once borg could open the repository. SSH repositories get a confirmed host key and a login key.
/// </summary>
public sealed partial class RepositoryEditorViewModel : ViewModelBase
{
    private readonly AppServices _services;
    private readonly BorgInstallation? _borg;
    private readonly RepositoryConfig? _existing;
    private readonly Guid _id;
    private readonly PassphraseStore _passphrases;
    private readonly IReadOnlyList<RepositoryConfig> _otherRepositories;

    /// <summary>A key created and installed in this dialog: reused for retries, saved with the repository.</summary>
    private InstalledKey? _newKey;

    /// <summary>Add a repository, or edit <paramref name="existing"/> (its provider must be available).</summary>
    /// <param name="otherRepositories">The other repositories, to warn about keys shared in a way that cannot work.</param>
    public RepositoryEditorViewModel(AppServices services, BorgInstallation? borg, RepositoryConfig? existing = null,
        IReadOnlyList<RepositoryConfig>? otherRepositories = null)
    {
        _services = services;
        _borg = borg;
        _existing = existing;
        _otherRepositories = otherRepositories ?? [];
        CheckSchedules.CollectionChanged += (_, args) =>
        {
            OnPropertyChanged(nameof(HasCheckSchedules));
            foreach (var added in args.NewItems?.OfType<ScheduleItemViewModel>() ?? [])
                added.Changed += (_, _) => RefreshCheckConflicts();
            RefreshCheckConflicts();
        };
        _id = existing?.Id ?? Guid.NewGuid();
        _passphrases = new PassphraseStore(services);
        Dialogs = services.Dialogs;
        Providers = services.Plugins.RepositoryProviders.Select(provider => new ProviderOptionViewModel(provider)).ToList();
        SelectedEncryption = EncryptionOptions[0];
        SelectedBorgVersion = BorgVersionOptions[0];

        if (existing is null)
        {
            CanChangeServerReads = true;
            // Suggested for a repository on a BorgStudio Server: the server cleans up and checks (it gets the passphrase).
            ServerReads = true;
            SelectedProvider = Providers.FirstOrDefault();
            PassphraseStorage = PassphraseMode.Vault;
            KeyChoice = SshKeyChoice.Generate;
            Page = Providers.Count == 1 ? EditorPage.Details : EditorPage.SelectProvider;
            if (Page == EditorPage.Details)
                CreateFields(SelectedProvider!.Provider, values: null);
            RefreshKeys();
            return;
        }

        SelectedProvider = Providers.FirstOrDefault(option => option.Provider.Id == existing.ProviderId)
            ?? throw new InvalidOperationException($"Provider '{existing.ProviderId}' is not available.");
        Name = existing.Name;
        PassphraseStorage = existing.PassphraseMode == PassphraseMode.None ? PassphraseMode.Vault : existing.PassphraseMode;
        SelectedBorgVersion = BorgVersionOptions.First(option => option.Value == existing.BorgVersion);
        StorageWarnPercent = existing.StorageWarnPercent;
        StorageCapacityGigabytes = existing.StorageCapacity is { } capacity
            ? (capacity / (double)Gigabyte).ToString("0.##", System.Globalization.CultureInfo.CurrentCulture)
            : "";
        KeyChoice = existing.SshKeyId is null ? SshKeyChoice.Generate : SshKeyChoice.Keep;
        RestrictKey = (existing.SshKeyId is null || existing.SshKeyRestricted) && !IsSftpMount;
        UploadLimit = existing.Limits.UploadMegabytesPerSecond is { } limit ? (decimal)limit : null;
        LimitUpload = UploadLimit is not null;
        UploadOnlyBetween = existing.Limits.OnlyBetween;
        UploadFrom = existing.Limits.From.ToTimeSpan();
        UploadTo = existing.Limits.To.ToTimeSpan();
        LowPriority = existing.Limits.LowPriority;
        CheckAfterBackup = existing.Check.AfterBackup;
        CheckIntervalDays = existing.Check.IntervalDays;
        foreach (var schedule in existing.Check.Schedules)
            CheckSchedules.Add(new ScheduleItemViewModel(schedule, RemoveCheckSchedule));
        CheckCatchUp = existing.Check.CatchUp;
        PlugInEnabled = existing.PlugIn.Enabled;
        PlugInHours = existing.PlugIn.MinimumHours;
        CreateFields(SelectedProvider.Provider, existing.ProviderValues);
        Page = EditorPage.Details;
        RefreshKeys();
        Loading = Task.WhenAll(FindOutIfConvertibleAsync(existing), LoadServerReadingAsync(existing));
    }

    /// <summary>The passphrase the server gets when editing: as typed here, else as BorgStudio keeps it.</summary>
    private async Task<(string? Passphrase, string? Error)> ServerReadingPassphraseAsync(RepositoryConfig existing)
    {
        if (Passphrase.Length > 0)
            return (Passphrase, null);
        if (existing.PassphraseMode == PassphraseMode.None)
            return ("", null);
        if (existing.PassphraseMode is not (PassphraseMode.Vault or PassphraseMode.Stored))
            return (null, Strings.ServerReadsNeedsPassphrase);
        var (stored, cancelled, error) = await _passphrases.GetAsync(existing, existing.PassphraseMode, Dialogs);
        return error is not null || cancelled || stored is null ? (null, error ?? Strings.VaultNotUnlocked) : (stored, null);
    }

    /// <summary>Whether the server reads the repository already, and whether this account may change that.</summary>
    private async Task LoadServerReadingAsync(RepositoryConfig existing)
    {
        if (SelectedProvider?.Provider is not ServerProvider server)
            return;
        try
        {
            var repository = await server.GetRepositoryAsync(existing.ProviderValues, CancellationToken.None);
            _serverReadsInitially = ServerReads = repository.ServerReads;
            CanChangeServerReads = repository.CanManageServerReading;
        }
        catch (ServerException)
        {
            CanChangeServerReads = false;
        }
        _serverReadsKnown = true;
        OnPropertyChanged(nameof(ServerReadsNotAllowed));
    }

    /// <summary>
    /// Lets the server clean up and check the repository – it gets the passphrase <paramref name="passphrase"/> gives, the check
    /// interval used here and the clean-up rules of the repository's jobs – or takes that back, if the choice changed. Whether
    /// the server maintains the repository afterwards (<see cref="RepositoryConfig.MaintainedByServer"/>); <c>null</c> with the
    /// reason in <see cref="Errors"/>. An account that may not change it (a share) goes by what the server does.
    /// </summary>
    private async Task<bool?> ApplyServerReadingAsync(IRepositoryProvider provider, IReadOnlyDictionary<string, string> values,
        Func<Task<(string? Passphrase, string? Error)>> passphrase)
    {
        if (provider is not ServerProvider server)
            return false;
        if (ServerReads == _serverReadsInitially && IsEditing)
            return ServerReads;
        Busy(Strings.ServerReadsSaving, operation: null);
        try
        {
            var repository = await server.GetRepositoryAsync(values, CancellationToken.None);
            if (!repository.CanManageServerReading)
            {
                if (IsEditing)
                {
                    Errors.Add(Strings.ServerReadsNotAllowed);
                    return null;
                }
                // Someone else's repository: the owner decides; this computer follows.
                return repository.ServerReads;
            }
            if (ServerReads == repository.ServerReads && !IsEditing)
            {
                if (ServerReads)
                    await HandOverAsync(server, values);
                return ServerReads;
            }

            string? secret = null;
            if (ServerReads)
            {
                var (value, error) = await passphrase();
                if (error is not null)
                {
                    Errors.Add(error);
                    return null;
                }
                secret = value ?? "";
            }

            await server.SetServerReadingAsync(values, secret, CancellationToken.None);
            _serverReadsInitially = ServerReads;
            if (ServerReads)
                await HandOverAsync(server, values);
            return ServerReads;
        }
        catch (ServerException exception)
        {
            Errors.Add(exception.Message);
            return null;
        }
    }

    /// <summary>
    /// The server takes over: it checks as often as this computer did (by default monthly) and gets the clean-up rules of the
    /// repository's jobs (those that ran: their archives' names tell the prefix). What fails here follows with the next backup.
    /// </summary>
    private async Task HandOverAsync(ServerProvider server, IReadOnlyDictionary<string, string> values)
    {
        var interval = CheckAfterBackup && CheckIntervalDays is { } days ? (int)days : HasCheckSchedules ? 7 : Core.Checks.CheckPolicy.None.IntervalDays;
        try
        {
            await server.SetCheckScheduleAsync(values, Math.Clamp(interval, 1, 365), null, CancellationToken.None);
        }
        catch (ServerException)
        {
            // Shares may not set the schedule; the owner's stays.
        }
        foreach (var job in _services.Jobs.Load().Where(job => job.RepositoryId == _id && job.LastRun?.ArchiveName is not null))
            await _services.Maintainers.SetRetentionAsync(job, job.LastRun!.ArchiveName!, CancellationToken.None);
    }

    // --- BorgStudio Server: a paired server and a repository there ---

    /// <summary>A repository on a BorgStudio Server.</summary>
    public bool IsServer => SelectedProvider?.Provider is ServerProvider;

    /// <summary>Adding: the paired servers and their repositories (<c>null</c> for other providers and when editing).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowServerPicker))]
    public partial ServerRepositoryPicker? Server { get; private set; }

    public bool ShowServerPicker => Server is not null;

    /// <summary>Editing: where the repository is ("backup.example.org · admin/laptop").</summary>
    public string? ServerSummary => IsEditing && IsServer
        ? BorgTexts.Format(Strings.ServerSummary,
            ServerAddress.Display(_existing!.ProviderValues.GetValueOrDefault(ServerProvider.ServerKey) ?? ""),
            _existing.ProviderValues.GetValueOrDefault(ServerProvider.RepositoryNameKey) ?? "")
        : null;

    public bool HasServerSummary => ServerSummary is not null;

    /// <summary>
    /// The server reads the repository itself with its passphrase (archives in its web interface, without reports). Off
    /// by default; changed on the server when saving.
    /// </summary>
    [ObservableProperty]
    public partial bool ServerReads { get; set; }

    /// <summary>The other choice: this computer cleans up and checks (the passphrase stays here only).</summary>
    public bool ClientMaintains
    {
        get => !ServerReads;
        set => ServerReads = !value;
    }

    /// <summary>The server checks the repository: the check settings here rest.</summary>
    public bool ChecksRest => IsServer && ServerReads;

    partial void OnServerReadsChanged(bool value)
    {
        OnPropertyChanged(nameof(ClientMaintains));
        OnPropertyChanged(nameof(ChecksRest));
    }

    /// <summary>The account may switch it (owner, administrators); when editing only known once the server answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerReadsNotAllowed))]
    public partial bool CanChangeServerReads { get; set; }

    /// <summary>The server answered and does not let this account switch it.</summary>
    public bool ServerReadsNotAllowed => _serverReadsKnown && !CanChangeServerReads;

    private bool _serverReadsInitially;
    private bool _serverReadsKnown;

    partial void OnCreateNewChanged(bool value)
    {
        if (Server is not null)
            Server.CreateNew = value;
    }

    // --- USB drive: backing up when it is attached ---

    /// <summary>A USB drive repository: it can back up when the drive is attached.</summary>
    public bool IsUsb => SelectedProvider?.Provider is UsbRepositoryProvider;

    [ObservableProperty]
    public partial bool PlugInEnabled { get; set; }

    [ObservableProperty]
    public partial decimal? PlugInHours { get; set; } = PlugInBackup.DefaultMinimumHours;

    /// <summary>Attaching is only noticed while BorgStudio runs in the background.</summary>
    public bool PlugInNeedsBackground => _services.Settings.Load().ScheduleRunner != Core.Settings.ScheduleRunner.Background;

    private PlugInBackup PlugInPolicy => IsUsb
        ? new PlugInBackup { Enabled = PlugInEnabled, MinimumHours = (int)Math.Clamp(PlugInHours ?? PlugInBackup.DefaultMinimumHours, 0, 720) }
        : new PlugInBackup();

    /// <summary>What the editor looks up after opening (tests wait for it).</summary>
    internal Task Loading { get; } = Task.CompletedTask;

    // --- Local folder on an external drive -> USB drive ---

    /// <summary>A local repository on a removable or external drive: it can be kept as a USB drive repository instead.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConvertToUsb))]
    public partial bool CanConvertToUsb { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConvertToUsb))]
    public partial bool ConvertedToUsb { get; private set; }

    public bool ShowConvertToUsb => CanConvertToUsb && !ConvertedToUsb;

    private UsbRepositoryProvider? UsbProvider =>
        Providers.Select(option => option.Provider).OfType<UsbRepositoryProvider>().FirstOrDefault();

    private async Task FindOutIfConvertibleAsync(RepositoryConfig existing)
    {
        if (existing.ProviderId != "local" || UsbProvider is not { } usb
            || existing.ProviderValues.GetValueOrDefault(UsbRepositoryProvider.PathKey) is not { Length: > 0 } path)
            return;
        try
        {
            CanConvertToUsb = await usb.Drives.IsExternalAsync(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            CanConvertToUsb = false;
        }
    }

    /// <summary>"Als USB-Laufwerk führen": the same folder, from now on looked for by the repository ID; saved with "Speichern".</summary>
    [RelayCommand]
    private void ConvertToUsb()
    {
        if (Providers.FirstOrDefault(option => option.Provider is UsbRepositoryProvider) is not { } usb)
            return;
        var path = Fields.FirstOrDefault(field => field.Key == UsbRepositoryProvider.PathKey)?.Value ?? "";
        SelectedProvider = usb;
        CreateFields(usb.Provider, new Dictionary<string, string> { [UsbRepositoryProvider.PathKey] = path });
        ConvertedToUsb = true;
    }

    public enum EditorPage
    {
        SelectProvider,
        Details,
    }

    /// <summary>Where nested dialogs (host key confirmation) appear; set by the editor window.</summary>
    public IDialogService Dialogs { get; set; }

    public RepositoryEditorResult? Result { get; private set; }

    public event EventHandler? CloseRequested;

    public bool IsEditing => _existing is not null;

    public string Title => IsEditing ? Strings.EditorTitleEdit : Strings.EditorTitleAdd;

    // --- Page 1: provider ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProviderPage), nameof(IsDetailsPage), nameof(CanGoBack))]
    public partial EditorPage Page { get; set; }

    public bool IsProviderPage => Page == EditorPage.SelectProvider;

    public bool IsDetailsPage => Page == EditorPage.Details;

    public IReadOnlyList<ProviderOptionViewModel> Providers { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    [NotifyPropertyChangedFor(nameof(IsSsh), nameof(IsUsb), nameof(IsServer), nameof(IsProvisioned), nameof(ShowInstallOptions), nameof(KeyGenerateText),
        nameof(IsSftpMount), nameof(ServerSummary), nameof(HasServerSummary), nameof(ChecksRest))]
    public partial ProviderOptionViewModel? SelectedProvider { get; set; }

    // --- Page 2: details ---

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<FieldViewModel> Fields { get; set; } = [];

    /// <summary>Adding: create a new repository instead of connecting an existing one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEncryption), nameof(UsesPassphrase), nameof(ShowPassphraseConfirmation),
        nameof(PassphraseHint), nameof(ConfirmText))]
    public partial bool CreateNew { get; set; }

    public bool ShowModeChoice => !IsEditing;

    public IReadOnlyList<Option<BorgEncryption>> EncryptionOptions { get; } =
    [
        new(BorgEncryption.RepokeyBlake2, Strings.EncryptionRepokey),
        new(BorgEncryption.KeyfileBlake2, Strings.EncryptionKeyfile),
        new(BorgEncryption.None, Strings.EncryptionNone),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesPassphrase), nameof(ShowPassphraseConfirmation), nameof(EncryptionHint))]
    public partial Option<BorgEncryption> SelectedEncryption { get; set; }

    public bool ShowEncryption => !IsEditing && CreateNew;

    public string? EncryptionHint => SelectedEncryption.Value switch
    {
        BorgEncryption.KeyfileBlake2 => Strings.EncryptionKeyfileHint,
        BorgEncryption.None => Strings.EncryptionNoneHint,
        _ => null,
    };

    /// <summary>Whether a passphrase is involved at all (not for unencrypted repositories).</summary>
    public bool UsesPassphrase => _existing is not null
        ? _existing.PassphraseMode != PassphraseMode.None
        : !CreateNew || SelectedEncryption.Value != BorgEncryption.None;

    [ObservableProperty]
    public partial string Passphrase { get; set; } = "";

    [ObservableProperty]
    public partial string PassphraseConfirmation { get; set; } = "";

    public bool ShowPassphraseConfirmation => !IsEditing && CreateNew && UsesPassphrase;

    public string PassphraseHint =>
        IsEditing ? Strings.EditorPassphraseEditHint
        : CreateNew ? Strings.EditorPassphraseCreateHint
        : Strings.EditorPassphraseConnectHint;

    /// <summary>Where the passphrase is kept: <see cref="PassphraseMode.Vault"/>, <see cref="PassphraseMode.Stored"/> (keychain) or asked for.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StorageVault), nameof(StorageKeychain), nameof(StorageAsk))]
    public partial PassphraseMode PassphraseStorage { get; set; }

    public bool StorageVault
    {
        get => PassphraseStorage == PassphraseMode.Vault;
        set { if (value) PassphraseStorage = PassphraseMode.Vault; }
    }

    public bool StorageKeychain
    {
        get => PassphraseStorage == PassphraseMode.Stored;
        set { if (value) PassphraseStorage = PassphraseMode.Stored; }
    }

    public bool StorageAsk
    {
        get => PassphraseStorage == PassphraseMode.Ask;
        set { if (value) PassphraseStorage = PassphraseMode.Ask; }
    }

    public bool CanUseKeychain => _services.SecretStore.IsAvailable;

    public bool KeychainUnavailable => !_services.SecretStore.IsAvailable;

    /// <summary>The storage that will actually be used (the keychain only where there is one).</summary>
    private PassphraseMode EffectiveStorage =>
        PassphraseStorage == PassphraseMode.Stored && !CanUseKeychain ? PassphraseMode.Ask : PassphraseStorage;

    // --- SSH login ---

    public bool IsSsh => SelectedProvider?.Provider.UsesSsh == true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeyChoiceKeep), nameof(KeyChoiceGenerate), nameof(KeyChoiceExisting), nameof(ShowInstallOptions))]
    public partial SshKeyChoice KeyChoice { get; set; }

    public bool ShowKeepKeyOption => _existing?.SshKeyId is not null;

    public bool KeyChoiceKeep
    {
        get => KeyChoice == SshKeyChoice.Keep;
        set { if (value) KeyChoice = SshKeyChoice.Keep; }
    }

    public bool KeyChoiceGenerate
    {
        get => KeyChoice == SshKeyChoice.Generate;
        set { if (value) KeyChoice = SshKeyChoice.Generate; }
    }

    public bool KeyChoiceExisting
    {
        get => KeyChoice == SshKeyChoice.Existing;
        set { if (value) KeyChoice = SshKeyChoice.Existing; }
    }

    /// <summary>Used once to install a key; never stored.</summary>
    [ObservableProperty]
    public partial string ServerPassword { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SharedKeyWarning), nameof(HasSharedKeyWarning))]
    public partial bool RestrictKey { get; set; } = true;

    /// <summary>The keys in the vault to choose from (empty while it is not set up).</summary>
    public ObservableCollection<SshKeyOption> AvailableKeys { get; } = [];

    public bool HasNoKeys => AvailableKeys.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SharedKeyWarning), nameof(HasSharedKeyWarning))]
    public partial SshKeyOption? SelectedKey { get; set; }

    /// <summary>A key from the list: also add it to the server's authorized_keys (with the server password).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SharedKeyWarning), nameof(HasSharedKeyWarning), nameof(ShowInstallOptions))]
    public partial bool InstallExistingKey { get; set; }

    /// <summary>Server password and restriction: for a generated key, or a key from the list that is to be installed.</summary>
    public bool ShowInstallOptions => !IsProvisioned
        && (KeyChoice == SshKeyChoice.Generate || (KeyChoice == SshKeyChoice.Existing && InstallExistingKey));

    /// <summary>The service sets up keys itself (or the user does, in its web interface): no server password, no restriction.</summary>
    public bool IsProvisioned => SelectedProvider?.Provider is ISshKeyProvisioner;

    /// <summary>
    /// A server with SFTP only, mounted with sshfs: its key must not be restricted to borg serve (that would block SFTP).
    /// </summary>
    public bool IsSftpMount => SelectedProvider?.Provider is { UsesSsh: true } provider && SampleLocation(provider)?.MountOverSftp == true;

    private static RepositoryLocation? SampleLocation(IRepositoryProvider provider)
    {
        try
        {
            return provider.GetLocation(provider.Fields.ToDictionary(field => field.Key, field => field.DefaultValue ?? "x"));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or KeyNotFoundException)
        {
            return null;
        }
    }

    partial void OnSelectedProviderChanged(ProviderOptionViewModel? value)
    {
        if (IsSftpMount)
            RestrictKey = false;
    }

    /// <summary>"Neuen Schlüssel erzeugen …": with the server password, or registered at the service.</summary>
    public string KeyGenerateText => IsProvisioned
        ? BorgTexts.Format(Strings.EditorKeyGenerateProvisioned, SelectedProvider!.DisplayName)
        : Strings.EditorKeyGenerate;

    /// <summary>
    /// The chosen key is already used by another repository on the same account and one of them is restricted to its
    /// repository: the server only uses the first matching line of authorized_keys, so one of them would fail.
    /// </summary>
    public string? SharedKeyWarning
    {
        get
        {
            if (KeyChoice != SshKeyChoice.Existing || SelectedKey is null || CurrentEndpoint() is not { } endpoint)
                return null;
            var restrictedHere = InstallExistingKey && RestrictKey;
            var shared = _otherRepositories.Where(other => other.Id != _id && other.SshKeyId == SelectedKey.Key.Id)
                .Select(other => (Repository: other, Endpoint: EndpointOf(other)))
                .Where(other => other.Endpoint is { } e && e.Host == endpoint.Host && e.Port == endpoint.Port && e.User == endpoint.User)
                .ToList();
            return shared.Count > 0 && (restrictedHere || shared.Any(other => other.Repository.SshKeyRestricted))
                ? BorgTexts.Format(Strings.EditorSharedRestrictedKey, shared[0].Repository.Name)
                : null;
        }
    }

    public bool HasSharedKeyWarning => SharedKeyWarning is not null;

    partial void OnKeyChoiceChanged(SshKeyChoice value) => OnPropertyChanged(nameof(SharedKeyWarning));

    /// <summary>Imports a private key file into the key list and selects it.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ImportKeyAsync()
    {
        Errors.Clear();
        if (!await UnlockVaultAsync())
            return;
        if (await Dialogs.PickOpenFileAsync(Strings.KeysImportTitle) is not { } file)
            return;

        var (key, error) = await SshKeyImport.ImportAsync(_services, Dialogs, file);
        if (error is not null)
            Errors.Add(error);
        if (key is null)
            return;

        RefreshKeys();
        SelectedKey = AvailableKeys.FirstOrDefault(option => option.Key.Id == key.Id);
        KeyChoice = SshKeyChoice.Existing;
    }

    /// <summary>Fills <see cref="AvailableKeys"/> from the vault (if it is open).</summary>
    private void RefreshKeys()
    {
        var selected = SelectedKey?.Key.Id;
        AvailableKeys.Clear();
        if (_services.Vault.State == VaultState.Unlocked)
            foreach (var key in _services.Vault.Keys)
                AvailableKeys.Add(new SshKeyOption(key));
        SelectedKey = AvailableKeys.FirstOrDefault(option => option.Key.Id == selected) ?? AvailableKeys.FirstOrDefault();
        OnPropertyChanged(nameof(HasNoKeys));
    }

    private SshEndpoint? CurrentEndpoint()
    {
        try
        {
            return SelectedProvider?.Provider.GetLocation(Fields.ToDictionary(field => field.Key, field => field.Value.Trim())).Ssh;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private SshEndpoint? EndpointOf(RepositoryConfig repository)
    {
        try
        {
            return _services.Plugins.FindRepositoryProvider(repository.ProviderId)?.GetLocation(repository.ProviderValues).Ssh;
        }
        catch (Exception exception) when (exception is KeyNotFoundException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    // --- Advanced ---

    public IReadOnlyList<Option<BorgVersionPreference>> BorgVersionOptions { get; } =
    [
        new(BorgVersionPreference.Auto, Strings.BorgVersionAuto),
        new(BorgVersionPreference.Borg1, Strings.BorgVersionBorg1),
        new(BorgVersionPreference.Borg2, Strings.BorgVersionBorg2),
    ];

    [ObservableProperty]
    public partial Option<BorgVersionPreference> SelectedBorgVersion { get; set; }

    private const long Gigabyte = 1024L * 1024 * 1024;

    /// <summary>Warn below this share of free space (percent); 0: no warning.</summary>
    [ObservableProperty]
    public partial decimal? StorageWarnPercent { get; set; } = RepositoryConfig.DefaultStorageWarnPercent;

    /// <summary>What the repository may take up on its server, in GB (servers BorgStudio cannot ask); empty: unknown.</summary>
    [ObservableProperty]
    public partial string StorageCapacityGigabytes { get; set; } = "";

    /// <summary>The capacity typed in; <c>null</c> if empty, <c>-1</c> if it is no number.</summary>
    private long? StorageCapacity =>
        StorageCapacityGigabytes.Trim() is { Length: > 0 } text
            ? double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var gigabytes) && gigabytes > 0
                ? (long)(gigabytes * Gigabyte)
                : -1
            : null;

    private int WarnPercent => (int)Math.Clamp(StorageWarnPercent ?? 0, 0, 90);

    // --- Limits ---

    /// <summary>Uploads to the server are limited (server repositories only).</summary>
    [ObservableProperty]
    public partial bool LimitUpload { get; set; }

    /// <summary>MB/s.</summary>
    [ObservableProperty]
    public partial decimal? UploadLimit { get; set; }

    [ObservableProperty]
    public partial bool UploadOnlyBetween { get; set; }

    [ObservableProperty]
    public partial TimeSpan? UploadFrom { get; set; } = new TimeSpan(8, 0, 0);

    [ObservableProperty]
    public partial TimeSpan? UploadTo { get; set; } = new TimeSpan(18, 0, 0);

    [ObservableProperty]
    public partial bool LowPriority { get; set; }

    private Core.Repositories.TransferLimits Limits => new()
    {
        UploadMegabytesPerSecond = IsSsh && LimitUpload && UploadLimit is > 0 and var limit ? (double)limit : null,
        OnlyBetween = UploadOnlyBetween,
        From = TimeOnly.FromTimeSpan(UploadFrom is { } from && from >= TimeSpan.Zero && from < TimeSpan.FromDays(1) ? from : new TimeSpan(8, 0, 0)),
        To = TimeOnly.FromTimeSpan(UploadTo is { } to && to >= TimeSpan.Zero && to < TimeSpan.FromDays(1) ? to : new TimeSpan(18, 0, 0)),
        LowPriority = LowPriority,
    };

    // --- Checks ---

    /// <summary>Check after a backup when the last check is older than <see cref="CheckIntervalDays"/>.</summary>
    [ObservableProperty]
    public partial bool CheckAfterBackup { get; set; }

    [ObservableProperty]
    public partial decimal? CheckIntervalDays { get; set; } = new Core.Checks.CheckPolicy().IntervalDays;

    /// <summary>When the repository is checked by itself, besides after backups.</summary>
    public ObservableCollection<ScheduleItemViewModel> CheckSchedules { get; } = [];

    public bool HasCheckSchedules => CheckSchedules.Count > 0;

    /// <summary>Jobs of the repository whose schedules start together with the checks; <c>null</c> if none (or a new repository).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCheckConflict))]
    public partial string? CheckConflictText { get; private set; }

    public bool HasCheckConflict => CheckConflictText is not null;

    private void RefreshCheckConflicts()
    {
        if (_existing is null)
            return;
        var jobs = _services.Jobs.Load().Where(job => job.RepositoryId == _existing.Id).ToList();
        CheckConflictText = BorgTexts.ScheduleConflicts([.. jobs
            .Select(job => ScheduleConflicts.FirstShared(CheckSchedules.Select(schedule => schedule.ToSchedule()), job.Schedules, DateTime.Now)
                is { } at ? new ScheduleConflict(job.Name, at) : null)
            .OfType<ScheduleConflict>()]);
    }

    [ObservableProperty]
    public partial bool CheckCatchUp { get; set; } = true;

    [RelayCommand]
    private void AddCheckSchedule() =>
        CheckSchedules.Add(new ScheduleItemViewModel(new BackupSchedule { Kind = ScheduleKind.MonthlyWeekday, Time = new TimeOnly(3, 0) },
            RemoveCheckSchedule));

    private void RemoveCheckSchedule(ScheduleItemViewModel schedule) => CheckSchedules.Remove(schedule);

    private Core.Checks.CheckPolicy CheckPolicy => new()
    {
        AfterBackup = CheckAfterBackup,
        IntervalDays = (int)Math.Clamp(CheckIntervalDays ?? 30, 1, 365),
        Schedules = [.. CheckSchedules.Select(schedule => schedule.ToSchedule())],
        CatchUp = CheckCatchUp,
    };

    public ObservableCollection<string> Errors { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand), nameof(BackCommand), nameof(CancelCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>The step being worked on, with elapsed time and – from last time – roughly how long it takes.</summary>
    public ProgressViewModel Progress { get; } = new();

    /// <summary>Under which key the running step's duration is remembered; <c>null</c> if not worth it.</summary>
    private string? _busyKey;

    public string ConfirmText => IsEditing ? Strings.EditorSave : CreateNew ? Strings.EditorCreate : Strings.EditorConnect;

    public bool CanGoBack => !IsEditing && IsDetailsPage && Providers.Count > 1;

    // --- Commands ---

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        CreateFields(SelectedProvider!.Provider, values: null);
        Errors.Clear();
        Page = EditorPage.Details;
    }

    private bool CanGoNext() => SelectedProvider is not null;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void Back()
    {
        Errors.Clear();
        Page = EditorPage.SelectProvider;
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);


    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task ConfirmAsync()
    {
        Errors.Clear();
        var provider = SelectedProvider!.Provider;
        var values = EnteredValues(provider);

        var problems = Validate(provider, values);
        if (problems.Count > 0)
        {
            ShowErrors(problems);
            return;
        }

        IsBusy = true;
        try
        {
            if (_existing is not null)
                await SaveChangesAsync(_existing, provider, values);
            else
                await AddPreparedAsync(provider, values);
        }
        finally
        {
            FinishBusyStep();
            Progress.Stop();
            IsBusy = false;
        }

        // Only once idle: the window refuses to close while busy.
        if (Result is not null)
            CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool IsIdle() => !IsBusy;

    /// <summary>The next step starts; the previous one's duration is remembered if it went well.</summary>
    private void Busy(string text, string? operation)
    {
        FinishBusyStep();
        _busyKey = operation is null ? null
            : DurationHistory.Key(_existing is { } existing ? existing.Id.ToString("D") : $"provider-{SelectedProvider?.Provider.Id}", operation);
        Progress.Start(text, _busyKey is null ? null : _services.Durations.Get(_busyKey));
    }

    private void FinishBusyStep()
    {
        if (_busyKey is not null && Progress.IsActive && Errors.Count == 0)
            _services.Durations.Record(_busyKey, Progress.Elapsed);
        _busyKey = null;
    }

    private List<string> Validate(IRepositoryProvider provider, IReadOnlyDictionary<string, string> values)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Name))
            problems.Add(Strings.EditorNameRequired);
        if (Server is not null)
            problems.AddRange(Server.Validate());
        problems.AddRange(provider.Validate(values));
        if (IsSsh && StorageCapacity == -1)
            problems.Add(Strings.EditorCapacityInvalid);

        if (ShowPassphraseConfirmation)
        {
            if (Passphrase.Length == 0)
                problems.Add(Strings.EditorPassphraseRequired);
            else if (Passphrase != PassphraseConfirmation)
                problems.Add(Strings.EditorPassphraseMismatch);
        }

        // Switching an existing repository to "stored" needs the passphrase to store.
        if (_existing is { PassphraseMode: PassphraseMode.Ask } && EffectiveStorage != PassphraseMode.Ask && Passphrase.Length == 0)
            problems.Add(Strings.EditorPassphraseRequiredToStore);

        if (IsSsh)
        {
            if (KeyChoice == SshKeyChoice.Existing && SelectedKey is null && IsProvisioned)
                problems.Add(Strings.EditorKeyRequired);
            if (IsProvisioned)
                return problems;
            if (KeyChoice == SshKeyChoice.Generate && ServerPassword.Length == 0 && !HasInstalledKeyFor(provider, values))
                problems.Add(Strings.EditorServerPasswordRequired);
            if (KeyChoice == SshKeyChoice.Existing && SelectedKey is null)
                problems.Add(Strings.EditorKeyRequired);
            else if (KeyChoice == SshKeyChoice.Existing && InstallExistingKey && ServerPassword.Length == 0)
                problems.Add(Strings.EditorServerPasswordRequired);
        }

        return problems;
    }

    private async Task AddAsync(IRepositoryProvider provider, IReadOnlyDictionary<string, string> values)
    {
        if (_borg is not { Support: BorgSupport.Supported } borg)
        {
            Errors.Add(Strings.BorgNotReady);
            return;
        }

        // A service that sets up the key (and the repository) itself: first, as it decides where the repository is.
        if (provider is ISshKeyProvisioner provisioner)
        {
            if (!await UnlockVaultAsync() || await ProvisionAsync(provisioner, values) is not { } provisioned)
                return;
            values = provisioned;
        }

        var location = _editorLocation ?? provider.GetLocation(values);
        var borgVersion = SelectedBorgVersion.Value;
        if (RepositoryFormat.Resolve(borgVersion, location) == 2)
        {
            Errors.Add(Strings.Borg2NotSupported);
            return;
        }

        // Open (or set up) the vault before anything happens on the server, so cancelling changes nothing.
        // SSH keys live in the vault, so SSH repositories always need it.
        if ((IsSsh || (UsesPassphrase && EffectiveStorage == PassphraseMode.Vault)) && !await UnlockVaultAsync())
            return;

        var login = IsSsh ? await PrepareSshLoginAsync(location) : SshLogin.None;
        if (login is null)
            return;

        var passphrase = UsesPassphrase && Passphrase.Length > 0 ? Passphrase : null;
        if (CreateNew)
        {
            // Every new repository: a backup is only as good as its restore.
            await Dialogs.ShowMessageAsync(Strings.WarrantyTitle, Strings.WarrantyCreateMessage, Strings.WarrantyConfirm);
            Busy(Strings.Creating, "init");
            var created = await _services.BorgClient.InitAsync(borg, location, SelectedEncryption.Value, passphrase, login.Access);
            if (!created.Succeeded)
            {
                Errors.Add(BorgTexts.Describe(created.Error!));
                return;
            }
        }

        Busy(Strings.Checking, "info");
        var info = await _services.BorgClient.InfoAsync(borg, location, passphrase, login.Access);
        if (!info.Succeeded)
        {
            Errors.Add(BorgTexts.Describe(info.Error!));
            // Some services do not run the forced command of a restricted key (rsync.net does not document it).
            if (login.Restricted && info.Error!.Kind is BorgErrorKind.ConnectionFailed or BorgErrorKind.SshAuthenticationFailed or BorgErrorKind.Other)
                Errors.Add(Strings.EditorRestrictedKeyRefused);
            return;
        }

        var encrypted = info.Value!.EncryptionMode != "none";
        var repository = new RepositoryConfig
        {
            Id = _id,
            Name = Name.Trim(),
            ProviderId = provider.Id,
            ProviderValues = values,
            PassphraseMode = encrypted ? EffectiveStorage : PassphraseMode.None,
            BorgVersion = borgVersion,
            EncryptionMode = info.Value.EncryptionMode,
            BorgRepositoryId = info.Value.Id,
            SshKeyId = login.KeyId,
            SshKeyRestricted = login.Restricted,
            StorageWarnPercent = WarnPercent,
            StorageCapacity = IsSsh ? StorageCapacity : null,
            Check = CheckPolicy,
            PlugIn = PlugInPolicy,
            Limits = Limits,
        };

        if (repository.PassphraseMode is PassphraseMode.Vault or PassphraseMode.Stored
            && await _passphrases.SetAsync(repository, repository.PassphraseMode, Passphrase, Dialogs) is { } error)
        {
            Errors.Add(error);
            return;
        }

        if (!SaveNewKey(login) || !await StoreSecretsAsync(repository.Id))
            return;
        if (await ApplyServerReadingAsync(provider, values, () => Task.FromResult<(string?, string?)>((passphrase ?? "", null))) is not { } maintained)
            return;
        Result = new RepositoryEditorResult(repository with { MaintainedByServer = maintained }, CreateNew);
    }

    private async Task SaveChangesAsync(RepositoryConfig existing, IRepositoryProvider provider, IReadOnlyDictionary<string, string> values)
    {
        if (provider is IRepositoryPreparation preparation)
        {
            if (await PrepareAsync(preparation, values) is not { } prepared)
                return;
            values = prepared;
        }

        var repository = existing with
        {
            ProviderId = provider.Id,
            Name = Name.Trim(),
            ProviderValues = values,
            BorgVersion = SelectedBorgVersion.Value,
            StorageWarnPercent = WarnPercent,
            StorageCapacity = IsSsh ? StorageCapacity : null,
            Check = CheckPolicy,
            PlugIn = PlugInPolicy,
            Limits = Limits,
        };

        SshLogin? login = null;
        if (IsSsh && KeyChoice != SshKeyChoice.Keep)
        {
            if (!await UnlockVaultAsync())
                return;
            if (provider is ISshKeyProvisioner provisioner)
            {
                if (await ProvisionAsync(provisioner, values) is not { } provisioned)
                    return;
                values = provisioned;
                repository = repository with { ProviderValues = provisioned };
            }
            login = await PrepareSshLoginAsync(provider.GetLocation(values));
            if (login is null)
                return;
            repository = repository with { SshKeyId = login.KeyId, SshKeyRestricted = login.Restricted };
        }

        var oldMode = existing.PassphraseMode;
        var mode = oldMode == PassphraseMode.None ? PassphraseMode.None : EffectiveStorage;
        repository = repository with { PassphraseMode = mode };
        if (!await StorePassphraseAsync(existing, repository, oldMode, mode))
            return;

        // A replaced key stays in the key list (other repositories may use it); it can be deleted there.
        if (login is not null && !SaveNewKey(login))
            return;
        if (!await StoreSecretsAsync(repository.Id))
            return;
        if (await ApplyServerReadingAsync(provider, repository.ProviderValues, () => ServerReadingPassphraseAsync(existing)) is not { } maintained)
            return;

        Result = new RepositoryEditorResult(repository with { MaintainedByServer = maintained }, Created: false);
    }

    /// <summary>
    /// Confirms the server's host key and sets up the login key as chosen; <c>null</c> if that failed
    /// (the reason is in <see cref="Errors"/>).
    /// </summary>
    private async Task<SshLogin?> PrepareSshLoginAsync(RepositoryLocation location)
    {
        var endpoint = location.Ssh ?? throw new InvalidOperationException("SSH provider without SSH endpoint.");
        var knownHosts = _services.SshKeys.KnownHostsFile;

        // Includes confirming the host key: the user's time, nothing to remember.
        Busy(Strings.ContactingServer, operation: null);
        var (hostKey, problem) = await SshTrustDialog.EnsureTrustedAsync(_services.SshTrust, endpoint, Dialogs);
        if (hostKey is null)
        {
            Errors.Add(problem!);
            return null;
        }

        // Set up by the service (or by hand) before: nothing to install.
        if (endpoint.KeyInstallation == SshKeyInstallation.Provider && _provisioned is { } provisioned)
            return new SshLogin(new SshAccess(provisioned.Key.PrivateKey, knownHosts), provisioned.Key.Id, Restricted: false,
                provisioned.IsNew ? provisioned.Key : null);

        var remoteBorg = SshTrustDialog.RemoteBorg(location);
        if (KeyChoice == SshKeyChoice.Existing)
        {
            var chosen = SelectedKey!.Key;
            if (InstallExistingKey && !await InstallAsync(endpoint, hostKey, chosen.PublicKey, remoteBorg))
                return null;
            // Restricted only if installed that way here; otherwise it is unknown how the key was set up.
            var restricted = InstallExistingKey ? RestrictKey : _existing?.SshKeyId == chosen.Id && _existing.SshKeyRestricted;
            return new SshLogin(new SshAccess(chosen.PrivateKey, knownHosts), chosen.Id, restricted, NewKey: null);
        }

        if (_newKey is { } created && created.Fits(location, RestrictKey))
            return new SshLogin(new SshAccess(created.Key.PrivateKey, knownHosts), created.Key.Id, created.Restricted, created.Key);

        // A new key per attempt with different settings; the previous one was never saved.
        _newKey = null;
        var key = SshKeyEntry.Generate(Name.Trim(), KeyComment(), DateTimeOffset.Now);
        if (!await InstallAsync(endpoint, hostKey, key.PublicKey, remoteBorg))
            return null;

        _newKey = new InstalledKey(endpoint, remoteBorg, key, RestrictKey);
        return new SshLogin(new SshAccess(key.PrivateKey, knownHosts), key.Id, RestrictKey, key);
    }

    /// <summary>Where a provider that had to connect first put the repository (<see cref="AddPreparedAsync"/>).</summary>
    private RepositoryLocation? _editorLocation;

    /// <summary>
    /// Adding: a provider that has to set something up first (e.g. an iSCSI target) does so now – it may ask for
    /// administrator rights – and is connected for the time the repository is created or checked; then disconnected again.
    /// </summary>
    private async Task AddPreparedAsync(IRepositoryProvider provider, IReadOnlyDictionary<string, string> values)
    {
        if (provider is not IRepositoryPreparation preparation)
        {
            await AddAsync(provider, values);
            return;
        }
        if (await PrepareAsync(preparation, values) is not { } prepared)
            return;
        values = prepared;

        RepositoryConnection? connection = null;
        if (provider is IRepositoryConnector connector)
        {
            Busy(Strings.EditorConnecting, "connect");
            try
            {
                connection = await connector.ConnectAsync(new RepositoryConnectRequest(values), CancellationToken.None);
            }
            catch (RepositoryUnavailableException exception)
            {
                Errors.Add(exception.Message);
                return;
            }
            if (connection.UpdatedValues is { } updated)
                values = updated;
        }

        _editorLocation = connection?.Location;
        try
        {
            await AddAsync(provider, values);
        }
        finally
        {
            _editorLocation = null;
            if (connection is not null && await connection.DisconnectAsync() is { } problem)
                Errors.Add(problem);
        }
    }

    /// <summary>Lets the provider set up what it needs; the values to keep, or <c>null</c> with the reason in <see cref="Errors"/>.</summary>
    private async Task<IReadOnlyDictionary<string, string>?> PrepareAsync(IRepositoryPreparation preparation, IReadOnlyDictionary<string, string> values)
    {
        Busy(Strings.EditorPreparing, operation: null);
        try
        {
            var prepared = await preparation.PrepareAsync(new RepositoryPreparationRequest(values, EnteredSecrets(), _id), CancellationToken.None);
            var merged = new Dictionary<string, string>(values);
            foreach (var (name, value) in prepared)
                merged[name] = value;
            return merged;
        }
        catch (RepositoryUnavailableException exception)
        {
            Errors.Add(exception.Message);
            return null;
        }
    }

    /// <summary>The login key the service was given (<see cref="ProvisionAsync"/>); new ones are saved with the repository.</summary>
    private (SshKeyEntry Key, bool IsNew)? _provisioned;

    /// <summary>
    /// Gives the login key to the service – through its API, or by the user in its web interface (the key is shown to copy).
    /// Returns the values to keep (the service may have added the repository's address); <c>null</c> with the reason in
    /// <see cref="Errors"/>.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>?> ProvisionAsync(ISshKeyProvisioner provisioner, IReadOnlyDictionary<string, string> values)
    {
        var key = KeyChoice == SshKeyChoice.Existing ? SelectedKey!.Key
            : _provisioned is { IsNew: true } earlier ? earlier.Key
            : SshKeyEntry.Generate(Name.Trim(), KeyComment(), DateTimeOffset.Now);
        var isNew = KeyChoice != SshKeyChoice.Existing;

        Busy(Strings.InstallingKey, "provision-key");
        IReadOnlyDictionary<string, string>? provisioned;
        try
        {
            provisioned = await provisioner.ProvisionAsync(
                new SshKeyProvisionRequest(values, EnteredSecrets(), key.PublicKey, KeyComment(), Name.Trim(), CreateNew), CancellationToken.None);
        }
        catch (RepositoryUnavailableException exception)
        {
            Errors.Add(exception.Message);
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            Errors.Add(BorgTexts.Format(Strings.EditorProvisionFailed, exception.Message));
            return null;
        }

        if (provisioned is null)
        {
            // No API: the user adds the key in the service's web interface.
            FinishBusyStep();
            Progress.Stop();
            if (!await Dialogs.ShowPublicKeyAsync(Strings.EditorAddKeyTitle,
                    BorgTexts.Format(Strings.EditorAddKeyByHand, SelectedProvider!.DisplayName), key.PublicKey))
            {
                Errors.Add(Strings.EditorAddKeyCancelled);
                return null;
            }
            provisioned = values;
        }

        _provisioned = (key, isNew);
        // Keeps what the user entered; the service may add values (e.g. the address it created).
        var merged = new Dictionary<string, string>(values);
        foreach (var (name, value) in provisioned)
            merged[name] = value;
        return merged;
    }

    /// <summary>Adds <paramref name="publicKey"/> to the server with the server password; <c>false</c> with the reason in <see cref="Errors"/>.</summary>
    private async Task<bool> InstallAsync(SshEndpoint endpoint, SshHostKey hostKey, string publicKey, string remoteBorg)
    {
        Busy(Strings.InstallingKey, "install-key");
        try
        {
            await SshKeyInstaller.InstallAsync(_services.Ssh, endpoint, ServerPassword, hostKey, publicKey, RestrictKey, remoteBorg);
            return true;
        }
        catch (SshOperationException exception)
        {
            Errors.Add(SshTrustDialog.Describe(exception));
            return false;
        }
    }

    /// <summary>Puts a key created in this dialog into the vault; <c>false</c> with the reason in <see cref="Errors"/>.</summary>
    private bool SaveNewKey(SshLogin login)
    {
        if (login.NewKey is not { } key)
            return true;
        try
        {
            _services.Vault.SetKey(key);
            return true;
        }
        catch (VaultLockedException)
        {
            Errors.Add(Strings.VaultNotUnlocked);
            return false;
        }
    }

    private bool HasInstalledKeyFor(IRepositoryProvider provider, IReadOnlyDictionary<string, string> values) =>
        _newKey is { } created && created.Fits(provider.GetLocation(values), RestrictKey);


    private string KeyComment() =>
        $"borgstudio-{UnsafeCommentCharacters().Replace(Environment.MachineName, "_")}-{_id.ToString("N")[..8]}";

    /// <summary>
    /// Editing: stores a newly entered passphrase, or moves the stored one when only the storage changed (vault ↔ keychain),
    /// and removes it from where it no longer belongs. <c>false</c> if that failed (the reason is in <see cref="Errors"/>).
    /// </summary>
    private async Task<bool> StorePassphraseAsync(RepositoryConfig existing, RepositoryConfig repository,
        PassphraseMode oldMode, PassphraseMode mode)
    {
        if (mode is PassphraseMode.Vault or PassphraseMode.Stored)
        {
            string? secret = Passphrase.Length > 0 ? Passphrase : null;
            if (secret is null && mode != oldMode && oldMode is PassphraseMode.Vault or PassphraseMode.Stored)
            {
                var (stored, cancelled, readError) = await _passphrases.GetAsync(existing, oldMode, Dialogs);
                if (readError is not null || cancelled)
                {
                    Errors.Add(readError ?? Strings.VaultNotUnlocked);
                    return false;
                }

                secret = stored;
            }

            if (secret is not null && await _passphrases.SetAsync(repository, mode, secret, Dialogs) is { } error)
            {
                Errors.Add(error);
                return false;
            }
        }

        if (mode != oldMode && _passphrases.Delete(existing, oldMode) is { } deleteError)
        {
            Errors.Add(deleteError);
            return false;
        }

        return true;
    }

    /// <summary>Opens the vault (asking for the PIN or to set one up); <c>false</c> with the reason in <see cref="Errors"/>.</summary>
    private async Task<bool> UnlockVaultAsync()
    {
        try
        {
            if (await VaultAccess.EnsureUnlockedAsync(_services.Vault, Dialogs))
                return true;
            Errors.Add(Strings.VaultNotUnlocked);
        }
        catch (SecretBoxException exception)
        {
            Errors.Add(BorgTexts.Format(Strings.VaultError, exception.Message));
        }

        return false;
    }

    private void CreateFields(IRepositoryProvider provider, IReadOnlyDictionary<string, string>? values)
    {
        Fields = provider.Fields
            .Select(field => new FieldViewModel(field, values?.GetValueOrDefault(field.Key)))
            .ToList();
        FillSecrets(provider);

        Server = null;
        if (provider is ServerProvider server && _existing is null)
        {
            var picker = new ServerRepositoryPicker(_services, server, () => Dialogs) { CreateNew = CreateNew };
            picker.RepositoryChosen += (_, name) =>
            {
                if (string.IsNullOrWhiteSpace(Name))
                    Name = name;
            };
            Server = picker;
        }
    }

    /// <summary>
    /// The secret fields (e.g. an API token): this repository's, or – for a new one – one another repository of the same
    /// provider uses (the same account, most likely). Only while the vault is open.
    /// </summary>
    private void FillSecrets(IRepositoryProvider provider)
    {
        _secretsRead = false;
        if (_services.Vault.State != Core.Security.VaultState.Unlocked)
            return;
        var source = _existing?.ProviderId == provider.Id
            ? _existing
            : _services.RepositoryStore.Load().Repositories.FirstOrDefault(repository => repository.ProviderId == provider.Id
                && RepositorySecrets.Read(_services.Vault, repository, provider).Count > 0);
        var secrets = source is null ? new Dictionary<string, string>() : RepositorySecrets.Read(_services.Vault, source, provider);
        foreach (var field in Fields.Where(field => field.IsSecret))
            if (secrets.TryGetValue(field.Key, out var secret))
                field.Value = secret;
        _secretsRead = true;
    }

    /// <summary>Whether the secret fields show what is stored (an empty one then means "remove").</summary>
    private bool _secretsRead;

    /// <summary>The entered values without the secrets – plus values the provider keeps itself (no field of their own).</summary>
    private Dictionary<string, string> EnteredValues(IRepositoryProvider provider)
    {
        var values = new Dictionary<string, string>();
        if (_existing?.ProviderId == provider.Id)
            foreach (var (key, value) in _existing.ProviderValues.Where(pair => provider.Fields.All(field => field.Key != pair.Key)))
                values[key] = value;
        foreach (var field in Fields.Where(field => !field.IsSecret))
            values[field.Key] = field.Value.Trim();
        // Adding on a BorgStudio Server: the chosen server and repository (or the one to create).
        if (Server is not null && provider is ServerProvider)
            foreach (var (key, value) in Server.Values(Name))
                values[key] = value;
        return values;
    }

    private Dictionary<string, string> EnteredSecrets() =>
        Fields.Where(field => field.IsSecret && field.Value.Trim().Length > 0).ToDictionary(field => field.Key, field => field.Value.Trim());

    /// <summary>Stores the secret fields in the vault (removing cleared ones); <c>false</c> with the reason in <see cref="Errors"/>.</summary>
    private async Task<bool> StoreSecretsAsync(Guid repositoryId)
    {
        var secretFields = Fields.Where(field => field.IsSecret).ToList();
        if (secretFields.Count == 0 || (!_secretsRead && secretFields.All(field => field.Value.Trim().Length == 0)))
            return true;
        if (!await UnlockVaultAsync())
            return false;
        try
        {
            RepositorySecrets.Write(_services.Vault, repositoryId, secretFields.ToDictionary(field => field.Key, field => field.Value.Trim()));
            return true;
        }
        catch (Core.Security.VaultLockedException)
        {
            Errors.Add(Strings.VaultNotUnlocked);
            return false;
        }
    }

    private void ShowErrors(IEnumerable<string> problems)
    {
        foreach (var problem in problems)
            Errors.Add(problem);
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeCommentCharacters();

    /// <summary>How borg will log in: nothing for local repositories, a key for SSH ones.</summary>
    /// <param name="NewKey">A key created in this dialog, to be saved with the repository.</param>
    private sealed record SshLogin(SshAccess? Access, Guid? KeyId, bool Restricted, SshKeyEntry? NewKey)
    {
        public static SshLogin None { get; } = new(null, null, false, null);
    }

    /// <summary>A key installed on a server, and what it was installed for.</summary>
    private sealed record InstalledKey(SshEndpoint Endpoint, string RemoteBorg, SshKeyEntry Key, bool Restricted)
    {
        /// <summary>Whether the key works for <paramref name="location"/> as is: same server, account and restriction.</summary>
        public bool Fits(RepositoryLocation location, bool restricted) =>
            location.Ssh is { } endpoint
            && endpoint.Host == Endpoint.Host && endpoint.Port == Endpoint.Port && endpoint.User == Endpoint.User
            && restricted == Restricted
            && (!restricted || (endpoint.RepositoryPath == Endpoint.RepositoryPath && SshTrustDialog.RemoteBorg(location) == RemoteBorg));
    }
}

/// <summary>A key in the editor's key list.</summary>
public sealed record SshKeyOption(SshKeyEntry Key)
{
    public override string ToString() => $"{Key.Name}  ·  {Key.Type}  ·  {Key.Fingerprint}";
}

public sealed class ProviderOptionViewModel(IRepositoryProvider provider)
{
    public IRepositoryProvider Provider { get; } = provider;

    public string DisplayName => Provider.DisplayName;

    public string Description => Provider.Description;

    public bool IsUntested => Provider.IsUntested;
}

/// <summary>One input of the selected provider.</summary>
public sealed partial class FieldViewModel(ProviderField providerField, string? value) : ObservableObject
{
    public string Key => providerField.Key;

    public string Label => providerField.Required ? providerField.Label : $"{providerField.Label} ({Strings.Optional})";

    public string? Hint => providerField.Hint;

    public bool HasHint => !string.IsNullOrEmpty(providerField.Hint);

    public bool IsFolder => providerField.Kind == ProviderFieldKind.FolderPath;

    public bool IsChoice => providerField.Kind == ProviderFieldKind.Choice;

    public bool IsToggle => providerField.Kind == ProviderFieldKind.Toggle;

    public bool IsSecret => providerField.Kind == ProviderFieldKind.Secret;

    /// <summary>Hides what is typed into a secret field.</summary>
    public char PasswordChar => IsSecret ? '•' : '\0';

    public bool IsTextInput => !IsChoice && !IsToggle;

    /// <summary>A switch's state (<see cref="Value"/> is "true" or "false").</summary>
    public bool IsOn
    {
        get => bool.TryParse(Value, out var on) && on;
        set => Value = value ? "true" : "false";
    }

    public IReadOnlyList<Option<string>> Options { get; } =
        providerField.Options.Select(option => new Option<string>(option.Value, option.Label)).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedOption), nameof(IsOn))]
    public partial string Value { get; set; } = value ?? providerField.DefaultValue
        ?? (providerField.Kind switch
        {
            ProviderFieldKind.Choice => providerField.Options.FirstOrDefault()?.Value,
            ProviderFieldKind.Toggle => "false",
            _ => null,
        }) ?? "";

    /// <summary>The option matching <see cref="Value"/> (choice fields).</summary>
    public Option<string>? SelectedOption
    {
        get => Options.FirstOrDefault(option => option.Value == Value);
        set
        {
            if (value is not null)
                Value = value.Value;
        }
    }
}
