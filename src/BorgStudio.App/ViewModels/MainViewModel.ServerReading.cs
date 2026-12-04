using BorgStudio.App.Resources;
using BorgStudio.App.Services;
using BorgStudio.Core.Borg;
using BorgStudio.Core.Progress;
using BorgStudio.Core.Security;
using BorgStudio.Plugins;

namespace BorgStudio.App.ViewModels;

/// <summary>
/// Repositories their service reads (a BorgStudio Server that has the passphrase): the archive list comes from the
/// server, and so do the contents for the browser and the search. Restoring and mounting go through the server too –
/// or with borg on this computer, if the user chooses so. When the server cannot be reached, borg does it all (if it
/// is installed here).
/// </summary>
public partial class MainViewModel
{
    /// <summary>The repository whose archives the server listed, and whether the user may look inside them.</summary>
    private (Guid RepositoryId, bool CanReadContents)? _serverReading;

    /// <summary>The service that reads a repository, with the repository's provider values.</summary>
    private sealed record ServerReader(IRepositoryReader Reader, IReadOnlyDictionary<string, string> Values);

    /// <summary>borg works on this computer.</summary>
    private bool HasBorg => Borg is { Support: BorgSupport.Supported };

    /// <summary>The repository's provider can have it read by its service (it is asked whether it does).</summary>
    private ServerReader? ReaderOf(RepositoryItemViewModel item) =>
        _services.Plugins.FindRepositoryProvider(item.Config.ProviderId) is IRepositoryReader reader
            ? new ServerReader(reader, item.Config.ProviderValues)
            : null;

    /// <summary>The archives shown came from the server.</summary>
    private bool ArchivesFromServer(RepositoryItemViewModel? item) =>
        item is not null && _serverReading is { } reading && reading.RepositoryId == item.Config.Id;

    /// <summary>The server lets the user look inside the archives shown: browse, search, restore and mount through it.</summary>
    private ServerReader? ContentsThroughServer(RepositoryItemViewModel? item) =>
        item is not null && _serverReading is { CanReadContents: true } reading && reading.RepositoryId == item.Config.Id
            ? ReaderOf(item)
            : null;

    /// <summary>
    /// The archives as the server lists them. <c>false</c> if borg is to list them instead: the server does not read
    /// the repository, or it cannot be reached and borg can do it here.
    /// </summary>
    private async Task<bool> SyncServerArchivesAsync(RepositoryItemViewModel item, ServerReader reader)
    {
        var repositoryId = item.Config.Id;
        ArchivesError = null;
        IsLoadingArchives = true;
        ArchivesStatus = Archives.Count > 0 ? BorgTexts.Format(Strings.ArchivesChecking, Archives.Count) : Strings.ArchivesLoading;
        var listKey = DurationHistory.Key(repositoryId, "server-list");
        ArchivesProgress.Start(null, _services.Durations.Get(listKey));
        RemoteArchiveList? list;
        try
        {
            list = await Task.Run(() => reader.Reader.GetArchivesAsync(reader.Values, CancellationToken.None));
        }
        catch (RepositoryUnavailableException exception)
        {
            if (HasBorg)
                list = null;
            else
            {
                if (SelectedRepository?.Config.Id == repositoryId)
                {
                    ArchivesError = exception.Message;
                    RestoreArchivesStatus();
                }
                FinishServerLoad(repositoryId);
                return true;
            }
        }

        if (list is null)
        {
            if (_serverReading?.RepositoryId == repositoryId)
                _serverReading = null;
            IsLoadingArchives = false;
            return false;
        }

        _services.Durations.Record(listKey, ArchivesProgress.Elapsed);
        if (SelectedRepository?.Config.Id == repositoryId)
        {
            _serverReading = (repositoryId, list.CanReadContents);
            IReadOnlyList<BorgArchive> archives = [.. list.Archives.Select(ToBorgArchive)];
            _services.Archives.KeepContents(repositoryId, [.. archives.Select(archive => archive.Id)]);

            var selected = SelectedArchive?.Archive.Id;
            Archives.Clear();
            foreach (var archive in archives)
                Archives.Add(NewArchiveItem(item, archive));
            _shownOf = _archivesOf = repositoryId;
            SelectedArchive = Archives.FirstOrDefault(archive => archive.Archive.Id == selected);
            // Kept for the next start; the server knows the list already – nothing to report.
            _services.Archives.Save(repositoryId, archives);
            UpdateArchivesStatus();
        }
        FinishServerLoad(repositoryId);
        return true;
    }

    private void FinishServerLoad(Guid repositoryId)
    {
        IsLoadingArchives = false;
        NotifyArchiveCommands();
        if (SelectedRepository?.Config.Id != repositoryId)
            _ = EnsureArchivesAsync();
    }

    /// <summary>An archive as the server knows it; the sizes only if it knows them all.</summary>
    private static BorgArchive ToBorgArchive(RemoteArchive archive) =>
        new(archive.Name, archive.Id, archive.Start, archive.Duration,
            archive is { OriginalSize: { } original, CompressedSize: { } compressed, Files: { } files }
                ? new BorgArchiveStats(original, compressed, archive.AddedSize ?? 0, files)
                : null)
        {
            Comment = archive.Comment,
            Hostname = archive.Hostname,
            Username = archive.Username,
        };

    // --- Contents ---

    /// <summary>An archive's contents as the server lists them (as <c>borg list --json-lines</c> would).</summary>
    private static Task<BorgResult<ArchiveTree>> ReadServerContentsAsync(ServerReader reader, BorgArchive archive, IProgress<long>? read,
        CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var tree = new ArchiveTree();
            try
            {
                await reader.Reader.ReadContentsAsync(reader.Values, archive.Id, line =>
                {
                    if (BorgItem.Parse(line) is not { } item)
                        return;
                    tree.Add(item);
                    if (tree.EntryCount % 1000 == 0)
                        read?.Report(tree.EntryCount);
                }, read, cancellationToken);
                read?.Report(tree.EntryCount);
                return BorgResult<ArchiveTree>.Success(tree.Complete());
            }
            catch (Exception exception) when (ServerFailure(exception, cancellationToken) is { } error)
            {
                return BorgResult<ArchiveTree>.Failure(error);
            }
        });

    /// <summary>What went wrong talking to the server, as borg's errors say it; <c>null</c> for anything else.</summary>
    private static BorgError? ServerFailure(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        OperationCanceledException when cancellationToken.IsCancellationRequested => new BorgError(BorgErrorKind.Cancelled),
        RepositoryUnavailableException => new BorgError(BorgErrorKind.ConnectionFailed, exception.Message),
        InvalidOperationException => new BorgError(BorgErrorKind.Refused, exception.Message),
        IOException => new BorgError(BorgErrorKind.ConnectionFailed, exception.Message),
        _ => null,
    };

    /// <summary>The archive browser for an archive whose contents come from the server.</summary>
    private async Task OpenServerArchiveAsync(RepositoryItemViewModel item, ServerReader reader, ArchiveItemViewModel archive)
    {
        var repositoryId = item.Config.Id;
        var browser = new ArchiveBrowserViewModel(archive.Archive, archive.JobName) { Dialogs = _services.Dialogs };
        browser.RestoreFactory = (items, whole) =>
            NewServerRestore(item, reader, archive.Archive, items, whole, browser.Dialogs ?? _services.Dialogs);
        var source = NewServerContentsSource(item, reader);
        browser.VersionsFactory = node => new FileVersionsViewModel(source, node);

        using var cancellation = new CancellationTokenSource();
        BrowserLoad = Task.CompletedTask;
        if (_services.Archives.LoadContents(repositoryId, archive.Archive.Id) is { } cached)
            browser.Show(cached);
        else
            BrowserLoad = LoadServerContentsAsync(repositoryId, reader, archive.Archive, browser, cancellation);

        using (Tasks.Track(WindowTask(BorgTexts.Format(Strings.TaskBrowse, archive.Archive.Name), item.Name, browser.Progress, browser)))
            await _services.Dialogs.ShowArchiveBrowserAsync(browser);
        await cancellation.CancelAsync();
        await BrowserLoad;
    }

    private async Task LoadServerContentsAsync(Guid repositoryId, ServerReader reader, BorgArchive archive, ArchiveBrowserViewModel browser,
        CancellationTokenSource cancellation)
    {
        var key = DurationHistory.Key(repositoryId, "server-contents");
        long? expected = archive.Stats?.Files;
        browser.StartLoading(expected is null ? _services.Durations.Get(key) : null, cancellation.Cancel);
        var progress = new ViewModelProgress<long>(this, read => browser.ReportLoading(read, expected));

        var result = await ReadServerContentsAsync(reader, archive, progress, cancellation.Token);
        if (result.Value is { } tree)
        {
            _services.Durations.Record(key, browser.Progress.Elapsed);
            browser.Show(tree);
            await Task.Run(() => _services.Archives.SaveContents(repositoryId, archive.Id, tree));
        }
        else
            browser.Fail(result.Error!.Kind == BorgErrorKind.Cancelled
                ? Strings.BrowserLoadCancelled
                : BorgTexts.Format(Strings.BrowserLoadFailed, BorgTexts.Describe(result.Error)));
    }

    /// <summary>The archives in the tab, their contents from the cache or the server (for the search and the versions of a file).</summary>
    private ArchiveContentsSource NewServerContentsSource(RepositoryItemViewModel item, ServerReader reader)
    {
        var repositoryId = item.Config.Id;
        var key = DurationHistory.Key(repositoryId, "server-contents");
        return new ArchiveContentsSource
        {
            RepositoryName = item.Name,
            Archives = [.. Archives.Select(archive => archive.Archive)],
            IsCached = archive => _services.Archives.HasContents(repositoryId, archive.Id),
            LoadCached = archive => _services.Archives.LoadContents(repositoryId, archive.Id),
            Save = (archive, tree) => _services.Archives.SaveContents(repositoryId, archive.Id, tree),
            Read = (archive, read, cancellationToken) => ReadServerContentsAsync(reader, archive, read, cancellationToken),
            ExpectedRead = _services.Durations.Get(key),
            RecordRead = elapsed => _services.Durations.Record(key, elapsed),
            RestoreFactory = (archive, items) => NewServerRestore(item, reader, archive, items, whole: false, _services.Dialogs),
            VersionsOpened = versions => Tasks.TrackOnce(WindowTask(versions.Title, item.Name, versions.Progress, versions)),
        };
    }

    // --- Restoring ---

    /// <summary>
    /// Restoring from an archive the server reads: the server sends the files as tar, written here like borg would.
    /// If borg works here, the dialog also offers to restore with borg instead.
    /// </summary>
    private RestoreViewModel NewServerRestore(RepositoryItemViewModel item, ServerReader reader, BorgArchive archive,
        IReadOnlyList<ArchiveNode> items, bool whole, IDialogService dialogs)
    {
        var repositoryId = item.Config.Id;
        var borg = HasBorg ? Borg : null;
        var runtime = borg?.Runtime ?? (OperatingSystem.IsWindows() ? BorgRuntime.Wsl : BorgRuntime.Native);
        var restore = new RestoreViewModel(archive.Name, items, whole, runtime,
            (run, progress, cancellationToken) => ExtractFromServerAsync(reader, archive, items, run, progress, cancellationToken),
            dialogs,
            _services.Durations.Get(DurationHistory.Key(repositoryId, "contents")))
        {
            FromServer = true,
            BorgWay = borg is null ? null : async wayDialogs =>
            {
                if (await ConnectAsync(item) is not { } location
                    || await GetArchiveAccessAsync(item, location, wayDialogs) is not { } access)
                    return null;
                return (run, progress, cancellationToken) => Task.Run(() => _services.BorgClient.ExtractAsync(borg, location, archive.Name,
                    run.Paths, run.TargetDirectory, run.StripComponents, access.Passphrase.Value, access.Ssh.Access, progress, cancellationToken));
            },
        };
        Tasks.TrackOnce(WindowTask(BorgTexts.Format(Strings.TaskRestore, archive.Name), item.Name, restore.Progress, restore));
        return restore;
    }

    private static Task<BorgResult<BorgExtractResult>> ExtractFromServerAsync(ServerReader reader, BorgArchive archive,
        IReadOnlyList<ArchiveNode> items, RestoreRun run, IProgress<BorgExtractProgress>? progress, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var paths = run.Paths.ToHashSet(StringComparer.Ordinal);
            var total = items.Where(node => paths.Contains(node.BorgPath)).Sum(node => node.Size);
            try
            {
                await using var tar = await reader.Reader.OpenTarAsync(reader.Values, archive.Id, run.Paths, cancellationToken);
                return await TarRestore.ExtractAsync(tar, run, total, progress, cancellationToken);
            }
            catch (Exception exception) when (ServerFailure(exception, cancellationToken) is { } error)
            {
                return BorgResult<BorgExtractResult>.Failure(error);
            }
        });

    // --- Mounting ---

    /// <summary>
    /// For an archive the server reads: through the server (it shares the mount over SMB) or with borg here – asked
    /// every time if borg works here. <c>null</c> if cancelled.
    /// </summary>
    private async Task<bool?> MountThroughServerChosenAsync()
    {
        if (!HasBorg)
            return true;
        return await _services.Dialogs.ChooseAsync(Strings.MountWayTitle, Strings.MountWayMessage, Strings.WayThroughServer, Strings.WayWithBorg);
    }

    /// <summary>The server mounts the archive (or the whole repository) and shares it; BorgStudio signs in and opens it.</summary>
    private async Task MountThroughServerAsync(RepositoryItemViewModel item, ServerReader reader, BorgArchive? archive)
    {
        var repositoryId = item.Config.Id;
        ArchivesError = null;
        IsMounting = true;
        using var cancellation = new CancellationTokenSource();
        try
        {
            var key = DurationHistory.Key(repositoryId, archive is null ? "server-mount-all" : "server-mount");
            MountProgress.Start(BorgTexts.Format(Strings.Mounting, archive?.Name ?? item.Name), _services.Durations.Get(key), cancellation.Cancel);

            var smb = await reader.Reader.GetSmbAccessAsync(reader.Values, cancellation.Token);
            if (!smb.Available)
            {
                ArchivesError = BorgTexts.Format(Strings.MountFailed, Strings.MountServerNoShares);
                return;
            }
            if (!await VaultAccess.EnsureUnlockedAsync(_services.Vault, _services.Dialogs))
                return;
            var secret = SmbSecretName(smb);
            var password = smb.HasPassword ? _services.Vault.GetSecret(secret) : await SetSmbPasswordAsync(reader, smb, cancellation.Token);
            password ??= await _services.Dialogs.AskSecretAsync(Strings.SmbPasswordTitle, BorgTexts.Format(Strings.SmbPasswordAsk, smb.User, smb.Host));
            if (password is null)
                return;

            var mount = await reader.Reader.MountAsync(reader.Values, archive?.Id, cancellation.Token);
            string folder;
            try
            {
                folder = await _services.Smb.ConnectAsync(mount, smb.User, password, cancellation.Token);
            }
            catch (SmbSignInException exception)
            {
                password = await _services.Dialogs.AskSecretAsync(Strings.SmbPasswordTitle,
                    BorgTexts.Format(Strings.SmbPasswordAsk, smb.User, smb.Host), BorgTexts.Format(Strings.SmbPasswordWrong, exception.Message));
                if (password is null)
                    return;
                folder = await _services.Smb.ConnectAsync(mount, smb.User, password, cancellation.Token);
            }
            _services.Vault.SetSecret(secret, password);
            _services.Durations.Record(key, MountProgress.Elapsed);

            var handle = new ServerMountHandle(reader, archive?.Id, mount, _services.Smb);
            var entry = new MountItemViewModel(repositoryId, item.Name, archive?.Name, handle.Start(folder), OpenMountAsync, UnmountAsync)
            {
                ThroughServer = true,
            };
            Mounts.Add(entry);
            OnMountsChanged();
            _ = WatchMountAsync(entry);
            await _services.Dialogs.OpenFolderAsync(folder);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is RepositoryUnavailableException or InvalidOperationException or IOException
                                              or SmbSignInException or SecretBoxException)
        {
            ArchivesError = BorgTexts.Format(Strings.MountFailed, exception.Message);
        }
        finally
        {
            MountProgress.Stop();
            IsMounting = false;
        }
    }

    /// <summary>The user's SMB password for the server's shares, kept in the vault.</summary>
    private static string SmbSecretName(RemoteSmbAccess smb) => $"borgstudio-server-smb/{smb.Host}/{smb.User}";

    /// <summary>No SMB password on the server yet: the user chooses one, the server takes it. <c>null</c> if cancelled.</summary>
    private async Task<string?> SetSmbPasswordAsync(ServerReader reader, RemoteSmbAccess smb, CancellationToken cancellationToken)
    {
        string? error = null;
        while (true)
        {
            var password = await _services.Dialogs.AskSecretAsync(Strings.SmbPasswordTitle,
                BorgTexts.Format(Strings.SmbPasswordNew, smb.User, smb.Host), error);
            if (password is null)
                return null;
            try
            {
                await reader.Reader.SetSmbPasswordAsync(reader.Values, password, cancellationToken);
                return password;
            }
            catch (InvalidOperationException exception)
            {
                error = exception.Message;
            }
        }
    }

    /// <summary>
    /// A mount on the server, connected here: kept alive on the server while it is in the list (the server unmounts
    /// idle ones), disconnected and unmounted there when it is unmounted here.
    /// </summary>
    private sealed class ServerMountHandle(ServerReader reader, string? archiveId, RemoteMount mount, ISmbShares smb)
    {
        /// <summary>How often at least it tells the server the mount is still used.</summary>
        internal static TimeSpan LongestKeep { get; set; } = TimeSpan.FromMinutes(10);

        private readonly TaskCompletionSource<BorgError?> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();
        private RemoteMount _mount = mount;

        public BorgMount Start(string folder)
        {
            _ = KeepAsync();
            return new BorgMount(folder, null, _ended.Task, UnmountAsync);
        }

        private async Task KeepAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var wait = (_mount.ExpiresAt - DateTimeOffset.Now) / 2;
                wait = wait < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait > LongestKeep ? LongestKeep : wait;
                try
                {
                    await Task.Delay(wait, _stop.Token);
                    _mount = await reader.Reader.MountAsync(reader.Values, archiveId, _stop.Token);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (RepositoryUnavailableException)
                {
                    // Not reachable just now: try again on the next round.
                }
                catch (InvalidOperationException exception)
                {
                    _ended.TrySetResult(new BorgError(BorgErrorKind.Refused, exception.Message));
                    return;
                }
            }
        }

        private async Task<bool> UnmountAsync(bool force)
        {
            await _stop.CancelAsync();
            await smb.DisconnectAsync(_mount);
            try
            {
                await reader.Reader.UnmountAsync(reader.Values, _mount.Id, CancellationToken.None);
            }
            catch (RepositoryUnavailableException)
            {
                // The server unmounts it on its own once nobody keeps it.
            }
            _ended.TrySetResult(null);
            return true;
        }
    }
}
