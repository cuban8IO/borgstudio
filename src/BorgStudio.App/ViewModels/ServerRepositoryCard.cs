using System.Globalization;
using BorgStudio.App.Resources;
using BorgStudio.App.Services;
using BorgStudio.Core.Repositories;
using BorgStudio.Providers.Server;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BorgStudio.App.ViewModels;

/// <summary>
/// What the BorgStudio Server says about a repository on the repository's page: the server, this account's access, usage
/// and quota, who else uses it and the last access (unless the server hides those), a link to its page in the web
/// interface – and, when the pairing no longer works, "pair again".
/// </summary>
public sealed partial class ServerRepositoryCard : ObservableObject
{
    private readonly ServerProvider _provider;
    private readonly RepositoryConfig _repository;
    private readonly Func<ServerConnections> _connections;
    private readonly IDialogService _dialogs;

    public ServerRepositoryCard(ServerProvider provider, RepositoryConfig repository, Func<ServerConnections> connections, IDialogService dialogs)
    {
        _provider = provider;
        _repository = repository;
        _connections = connections;
        _dialogs = dialogs;
        Url = ServerAddress.Normalize(repository.ProviderValues.GetValueOrDefault(ServerProvider.ServerKey)) ?? "";
        var account = provider.Accounts.Find(Url);
        ServerText = account?.ToString() ?? ServerAddress.Display(Url);
        RepositoryText = repository.ProviderValues.GetValueOrDefault(ServerProvider.RepositoryNameKey) ?? "";
        WebPage = ServerProvider.WebPage(repository.ProviderValues);
    }

    public string Url { get; }

    public string ServerText { get; }

    [ObservableProperty]
    public partial string RepositoryText { get; private set; }

    public string? WebPage { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetails))]
    public partial bool IsLoaded { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    public partial string? AccessText { get; private set; }

    [ObservableProperty]
    public partial string? UsageText { get; private set; }

    /// <summary>The owner's quota over all their repositories, if they have one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOwnerQuota))]
    public partial string? OwnerQuotaText { get; private set; }

    public bool HasOwnerQuota => OwnerQuotaText is not null;

    [ObservableProperty]
    public partial string? DatastoreText { get; private set; }

    /// <summary>Who uses it ("alice (owner), bob (append only)"), or that the server does not tell.</summary>
    [ObservableProperty]
    public partial string? ParticipantsText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLastAccess))]
    public partial string? LastAccessText { get; private set; }

    public bool HasLastAccess => LastAccessText is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMoving))]
    public partial bool IsMoving { get; private set; }

    public bool HasMoving => IsMoving;

    /// <summary>The server's last check (when it reads the repository itself); <c>null</c> if it did none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServerCheck))]
    public partial string? ServerCheckText { get; private set; }

    public bool HasServerCheck => ServerCheckText is not null;

    [ObservableProperty]
    public partial bool ServerCheckFailed { get; private set; }

    /// <summary>Maintenance running on the server now (backups wait); <c>null</c> otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMaintenance))]
    public partial string? MaintenanceText { get; private set; }

    public bool HasMaintenance => MaintenanceText is not null;

    public bool HasDetails => IsLoaded && Problem is null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem), nameof(HasDetails))]
    public partial string? Problem { get; private set; }

    public bool HasProblem => Problem is not null;

    /// <summary>Pairing again helps (revoked, certificate changed, not paired).</summary>
    [ObservableProperty]
    public partial bool CanRepair { get; private set; }

    /// <summary>Raised after pairing again worked (the main window reloads its repositories' state).</summary>
    public event EventHandler? Repaired;

    /// <summary>The server cleans up and checks the repository (it has the passphrase); <c>null</c> until it answered.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMaintainedText))]
    public partial bool? ServerMaintains { get; private set; }

    /// <summary>"The server cleans up and checks this repository." – when it does.</summary>
    public bool HasMaintainedText => ServerMaintains == true;

    /// <summary>BorgStudio cleans up itself, and this account may hand it to the server: a hint with a button.</summary>
    [ObservableProperty]
    public partial bool CanHandOver { get; private set; }

    /// <summary>Raised with what the server said: whether it maintains the repository (the window keeps it with the repository).</summary>
    public event EventHandler<bool>? MaintenanceKnown;

    /// <summary>The user wants the server to take over (the window opens the repository's editor).</summary>
    public event EventHandler? HandOverRequested;

    private CancellationTokenSource? _following;

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var repository = await _provider.GetRepositoryAsync(_repository.ProviderValues, CancellationToken.None);
            Show(repository);
            Problem = null;
            CanRepair = false;
            ServerMaintains = repository.ServerReads;
            CanHandOver = !repository.ServerReads && repository.CanManageServerReading;
            MaintenanceKnown?.Invoke(this, repository.ServerReads);
        }
        catch (ServerException exception)
        {
            Problem = exception.Message;
            CanRepair = exception.Problem is ServerProblem.Revoked or ServerProblem.CertificateChanged
                || (exception.Problem == ServerProblem.NotPaired && _provider.Accounts.Find(Url) is null);
        }
        finally
        {
            IsLoading = false;
            IsLoaded = true;
        }
    }

    private void Show(ServerRepository repository)
    {
        RepositoryText = repository.FullName;
        AccessText = ServerTexts.Access(repository);
        UsageText = repository.QuotaBytes is { } quota
            ? BorgTexts.Format(Strings.ServerUsageQuota, BorgTexts.Size(repository.UsedBytes), BorgTexts.Size(quota),
                (int)Math.Round(100.0 * repository.UsedBytes / Math.Max(1, quota)))
            : BorgTexts.Format(Strings.ServerUsageNoQuota, BorgTexts.Size(repository.UsedBytes));
        OwnerQuotaText = repository.OwnerQuota is { } owner
            ? BorgTexts.Format(Strings.ServerOwnerQuota, repository.Owner, BorgTexts.Size(owner.UsedBytes), BorgTexts.Size(owner.QuotaBytes))
            : null;
        DatastoreText = repository.DatastoreFreeBytes is { } free
            ? BorgTexts.Format(Strings.ServerDatastoreFree, repository.Datastore, BorgTexts.Size(free))
            : repository.Datastore;
        ParticipantsText = repository.ParticipantsHidden
            ? Strings.ServerParticipantsHidden
            : string.Join(", ", repository.Participants.Select(participant => $"{participant.UserName} ({ServerTexts.ParticipantAccess(participant)})"));
        LastAccessText = repository.LastAccess is { } last
            ? BorgTexts.Format(Strings.ServerLastAccess, last.At.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), last.UserName, last.By)
            : repository.ParticipantsHidden ? null : Strings.ServerNeverAccessed;
        IsMoving = repository.IsMoving;
        ServerCheckFailed = repository.LastServerCheck?.Failed == true;
        ServerCheckText = repository.LastServerCheck is { } check
            ? BorgTexts.Format(check.Failed ? Strings.ServerCheckFailed : Strings.ServerCheckOk,
                check.At.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                check.VerifiedData ? Strings.ServerCheckWithData : "")
                + (check.Failed && check.Message is { Length: > 0 } message ? Environment.NewLine + message : "")
            : null;
        MaintenanceText = repository.MaintenanceRunning is { } running
            ? BorgTexts.Format(Strings.ServerMaintenanceRunning, ServerTexts.Maintenance(running.Kind),
                running.StartedAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture))
            : null;
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private void HandOver() => HandOverRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Has the server check the repository and follows it on the card until its result is there (it waits for backups,
    /// so it may start later). <c>null</c> when it was queued, else why not.
    /// </summary>
    public async Task<string?> StartCheckAsync(bool verifyData)
    {
        try
        {
            var before = (await _provider.GetRepositoryAsync(_repository.ProviderValues, CancellationToken.None)).LastServerCheck?.At;
            await _provider.StartServerCheckAsync(_repository.ProviderValues, verifyData, CancellationToken.None);
            MaintenanceText = Strings.ServerCheckQueued;
            _following?.Cancel();
            _following = new CancellationTokenSource();
            _ = FollowCheckAsync(before, _following.Token);
            return null;
        }
        catch (ServerException exception)
        {
            return exception.Message;
        }
    }

    /// <summary>Reloads the card every few seconds until the server's check has a newer result (at most a day).</summary>
    private async Task FollowCheckAsync(DateTimeOffset? before, CancellationToken cancellationToken)
    {
        var until = DateTimeOffset.Now.AddDays(1);
        while (!cancellationToken.IsCancellationRequested && DateTimeOffset.Now < until)
        {
            try
            {
                await Task.Delay(FollowInterval, cancellationToken);
                var repository = await _provider.GetRepositoryAsync(_repository.ProviderValues, cancellationToken);
                Show(repository);
                if (repository.LastServerCheck is { } check && check.At != before && repository.MaintenanceRunning is null)
                {
                    CheckFinished?.Invoke(this, check);
                    return;
                }
                MaintenanceText ??= Strings.ServerCheckQueued;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ServerException)
            {
                // Unreachable for a moment: keep following.
            }
        }
    }

    /// <summary>How often a check on the server is followed; tests make it short.</summary>
    public static TimeSpan FollowInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Raised when the check started here has its result.</summary>
    public event EventHandler<ServerCheck>? CheckFinished;

    [RelayCommand]
    private Task OpenInServerAsync() => WebPage is null ? Task.CompletedTask : _dialogs.OpenUrlAsync(WebPage);

    [RelayCommand]
    private async Task RepairAsync()
    {
        var outcome = await _connections().PairAsync(Url);
        if (outcome.Account is not null)
            Repaired?.Invoke(this, EventArgs.Empty);
        if (outcome.Problem is not null)
            Problem = outcome.Problem;
        else if (outcome.Account is not null)
            await LoadAsync();
    }
}
