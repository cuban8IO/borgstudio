using System.Collections.ObjectModel;
using System.Globalization;
using BorgStudio.App.Resources;
using BorgStudio.App.Services;
using BorgStudio.Core.Borg;
using BorgStudio.Core.Progress;
using BorgStudio.Plugins;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BorgStudio.App.ViewModels;

/// <summary>
/// The "Archives" tab. Opening it shows the archives cached from last time at once, then checks with borg in the
/// background: <c>borg list</c> for the archives themselves (quick), <c>borg info --last N</c> for duration and sizes
/// (slow: borg reads all metadata of an archive for its own share) – but only for archives not cached yet, which after a
/// backup is just the new one. Deleted archives change the own share of the others, so then the details are fetched again.
/// </summary>
public partial class MainViewModel
{
    public const int OverviewTab = 0;
    public const int JobsTab = 1;
    public const int ArchivesTab = 2;
    public const int StatisticsTab = 3;

    /// <summary>How many of the newest archives get details at a time.</summary>
    public const int ArchiveDetailsPage = 20;

    /// <summary>The repository whose archives are in <see cref="Archives"/> (from the cache or from borg).</summary>
    private Guid? _shownOf;

    /// <summary>The repository whose archives were checked with borg since it was selected.</summary>
    private Guid? _archivesOf;

    /// <summary>Login and passphrase used for the shown archives, so loading more details doesn't ask again.</summary>
    private (SshAccessHolder Ssh, PassphraseHolder Passphrase)? _archiveAccess;

    private Guid? _archiveAccessOf;

    public ObservableCollection<ArchiveItemViewModel> Archives { get; } = [];

    /// <summary>The selected tab of the repository details.</summary>
    [ObservableProperty]
    public partial int SelectedDetailsTab { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshArchivesCommand), nameof(LoadMoreArchiveDetailsCommand))]
    public partial bool IsLoadingArchives { get; private set; }

    /// <summary>
    /// How far loading is: <c>borg list</c> reports nothing, so its bar runs on how long it took last time; for the
    /// details borg reports archive by archive.
    /// </summary>
    public ProgressViewModel ArchivesProgress { get; } = new();

    partial void OnIsLoadingArchivesChanged(bool value)
    {
        if (!value)
            ArchivesProgress.Stop();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchivesStatus))]
    public partial string? ArchivesStatus { get; private set; }

    public bool HasArchivesStatus => ArchivesStatus is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchivesError))]
    public partial string? ArchivesError { get; private set; }

    public bool HasArchivesError => ArchivesError is not null;

    /// <summary>The load started by opening the tab, selecting a repository or a finished backup (tests wait for it).</summary>
    internal Task ArchivesLoad { get; private set; } = Task.CompletedTask;

    /// <summary>How many of the newest archives in a row have details.</summary>
    private int LeadingDetails => Archives.TakeWhile(archive => archive.HasDetails).Count();

    partial void OnSelectedDetailsTabChanged(int value)
    {
        _ = EnsureArchivesAsync();
        RefreshStatistics();
    }

    partial void OnIsBackupRunningChanged(bool value)
    {
        RefreshArchiveInProgress();
        NotifyArchiveCommands();
        RaiseBackgroundStateChanged();
        // borg waits for the repository lock, so the tab may have been opened during the backup without checking.
        if (!value)
            _ = EnsureArchivesAsync();
    }

    partial void OnIsWorkingChanged(bool value) => NotifyArchiveCommands();

    // Locking forgets the passphrase used for the shown archives; the next load asks the vault again.
    partial void OnIsVaultUnlockedChanged(bool value)
    {
        if (!value)
            _archiveAccess = null;
    }

    private void NotifyArchiveCommands()
    {
        RefreshArchivesCommand.NotifyCanExecuteChanged();
        LoadMoreArchiveDetailsCommand.NotifyCanExecuteChanged();
        OpenArchiveCommand.NotifyCanExecuteChanged();
        SearchArchivesCommand.NotifyCanExecuteChanged();
        MountArchiveCommand.NotifyCanExecuteChanged();
        MountRepositoryCommand.NotifyCanExecuteChanged();
        CompareArchivesCommand.NotifyCanExecuteChanged();
        CompareWithPreviousCommand.NotifyCanExecuteChanged();
        NotifyArchiveChangeCommands();
    }

    /// <summary>Another repository was selected: its archives are shown when the tab is (or gets) opened.</summary>
    private void ResetArchives()
    {
        Archives.Clear();
        _shownOf = null;
        _archivesOf = null;
        _archiveAccess = null;
        ArchivesStatus = null;
        ArchivesError = null;
        NotifyArchiveCommands();
        _ = EnsureArchivesAsync();
    }

    /// <summary>A backup added an archive: check again (only the new archive needs details).</summary>
    private void ArchivesChanged(Guid repositoryId)
    {
        if (_archivesOf == repositoryId)
            _archivesOf = null;
        _ = EnsureArchivesAsync();
    }

    private Task EnsureArchivesAsync()
    {
        if (SelectedDetailsTab != ArchivesTab || SelectedRepository is not { } item)
            return ArchivesLoad;

        if (_shownOf != item.Config.Id)
            ShowCachedArchives(item);
        if (_archivesOf != item.Config.Id && CanLoadArchives())
            ArchivesLoad = SyncArchivesAsync(item, refresh: false);
        return ArchivesLoad;
    }

    private void ShowCachedArchives(RepositoryItemViewModel item)
    {
        Archives.Clear();
        foreach (var archive in _services.Archives.Load(item.Config.Id) ?? [])
            Archives.Add(NewArchiveItem(item, archive));
        _shownOf = item.Config.Id;
        ArchivesError = null;
        RestoreArchivesStatus();
        NotifyArchiveCommands();
    }

    /// <summary>Checks the archives with borg again and fetches the details of the newest ones anew.</summary>
    [RelayCommand(CanExecute = nameof(CanLoadArchives))]
    private Task RefreshArchivesAsync() => ArchivesLoad = SyncArchivesAsync(SelectedRepository!, refresh: true);

    // borg locks the repository during a backup; other borg calls wait. A server that reads the repository lists it without borg.
    private bool CanLoadArchives() =>
        !IsLoadingArchives && !IsBackupRunning && !IsWorking && SelectedRepository?.Location is not null
        && !IsWorkedOnElsewhere(SelectedRepository.Config.Id)
        && (HasBorg || ReaderOf(SelectedRepository) is not null);

    [RelayCommand(CanExecute = nameof(CanLoadMoreDetails))]
    private async Task LoadMoreArchiveDetailsAsync()
    {
        var item = SelectedRepository!;
        IsLoadingArchives = true;
        try
        {
            await LoadDetailsAsync(item, LeadingDetails + ArchiveDetailsPage);
        }
        finally
        {
            IsLoadingArchives = false;
            if (SelectedRepository != item)
                _ = EnsureArchivesAsync();
        }
    }

    private bool CanLoadMoreDetails() =>
        CanLoadArchives() && _archivesOf is { } id && id == SelectedRepository!.Config.Id && LeadingDetails < Archives.Count
        && !ArchivesFromServer(SelectedRepository);

    /// <param name="refresh">Fetch the details of the newest archives again, even if they are cached.</param>
    private async Task SyncArchivesAsync(RepositoryItemViewModel item, bool refresh)
    {
        var repositoryId = item.Config.Id;
        ArchivesError = null;
        if (ReaderOf(item) is { } reader && await SyncServerArchivesAsync(item, reader))
            return;
        // The server does not read it, and borg is not (yet) found here: the cached archives stay.
        if (!HasBorg)
        {
            RestoreArchivesStatus();
            return;
        }
        if (await ConnectAsync(item) is not { } location)
        {
            ArchivesError = item.ResultText;
            return;
        }

        IsLoadingArchives = true;
        ArchivesStatus = Archives.Count > 0 ? BorgTexts.Format(Strings.ArchivesChecking, Archives.Count) : Strings.ArchivesLoading;
        try
        {
            if (await GetArchiveAccessAsync(item, location) is not { } access)
            {
                RestoreArchivesStatus();
                return;
            }

            var borg = Borg!;
            var listKey = DurationHistory.Key(repositoryId, "list");
            ArchivesProgress.Start(null, _services.Durations.Get(listKey));
            var listed = await Task.Run(() => _services.BorgClient.ListArchivesAsync(borg, location, access.Passphrase.Value, access.Ssh.Access));
            if (listed.Succeeded)
                _services.Durations.Record(listKey, ArchivesProgress.Elapsed);
            if (SelectedRepository?.Config.Id != repositoryId)
                return; // the user moved on
            NoteLock(SelectedRepository, listed.Error);
            BreakLockCommand.NotifyCanExecuteChanged();
            if (!listed.Succeeded)
            {
                ArchivesError = BorgTexts.Describe(listed.Error!);
                _archiveAccess = null;
                RestoreArchivesStatus();
                return;
            }

            // Keep the details borg worked out before – unless archives were deleted: that changes the others' own share.
            var newest = Math.Max(ArchiveDetailsPage, LeadingDetails);
            var known = Archives.Where(archive => archive.HasDetails).ToDictionary(archive => archive.Archive.Id, archive => archive.Archive);
            var listedIds = listed.Value!.Select(archive => archive.Id).ToHashSet();
            if (Archives.Any(archive => !listedIds.Contains(archive.Archive.Id)))
                known.Clear();

            // Contents of deleted archives are of no use any more.
            _services.Archives.KeepContents(repositoryId, listedIds);

            var selected = SelectedArchive?.Archive.Id;
            Archives.Clear();
            foreach (var (archive, index) in listed.Value!.Select((archive, index) => (archive, index)))
            {
                var details = known.GetValueOrDefault(archive.Id);
                // Refreshing fetches the newest again (their values stay visible meanwhile) and forgets the older ones.
                if (refresh && index >= newest)
                    details = null;
                // Name and comment as borg lists them now (renaming keeps the id; the sizes stay valid).
                Archives.Add(NewArchiveItem(item, details is null
                    ? archive
                    : details with
                    {
                        Name = archive.Name,
                        Comment = archive.Comment,
                        Hostname = archive.Hostname ?? details.Hostname,
                        Username = archive.Username ?? details.Username,
                    }));
            }
            _shownOf = _archivesOf = repositoryId;
            SelectedArchive = Archives.FirstOrDefault(archive => archive.Archive.Id == selected);
            SaveArchiveCache(repositoryId);

            var top = Math.Min(newest, Archives.Count);
            var missing = refresh ? top : Archives.Take(top).Select((archive, index) => archive.HasDetails ? 0 : index + 1).DefaultIfEmpty().Max();
            if (missing > 0)
                await LoadDetailsAsync(item, missing);
            else
                UpdateArchivesStatus();
        }
        finally
        {
            IsLoadingArchives = false;
            NotifyArchiveCommands();
            // Another repository was selected meanwhile: show its archives now. (Not after a failure: no retry loop.)
            if (SelectedRepository?.Config.Id != repositoryId)
                _ = EnsureArchivesAsync();
        }
    }

    /// <summary>Login and passphrase for the archives of <paramref name="item"/>, asked once per selection.</summary>
    /// <param name="dialogs">Asks on top of another window (the main window's if not given).</param>
    private async Task<(SshAccessHolder Ssh, PassphraseHolder Passphrase)?> GetArchiveAccessAsync(RepositoryItemViewModel item, RepositoryLocation location,
        IDialogService? dialogs = null)
    {
        if (_archiveAccess is { } cached && _archiveAccessOf == item.Config.Id)
            return cached;

        if (await GetSshAccessAsync(item, location, dialogs) is not { } ssh)
        {
            ArchivesError = item.ResultText;
            return null;
        }
        if (await GetPassphraseAsync(item, dialogs) is not { } passphrase)
            return null;

        _archiveAccess = (ssh, passphrase);
        _archiveAccessOf = item.Config.Id;
        return _archiveAccess;
    }

    /// <summary>Duration and sizes for the newest <paramref name="count"/> archives.</summary>
    private async Task LoadDetailsAsync(RepositoryItemViewModel item, int count)
    {
        count = Math.Min(count, Archives.Count);
        if (count == 0 || _archiveAccess is not { } access || await ConnectAsync(item) is not { } location)
        {
            UpdateArchivesStatus();
            return;
        }

        ArchivesStatus = BorgTexts.Format(Strings.ArchivesLoadingDetails, count);
        var borg = Borg!;
        // Remembered per archive: the next load may be for a different number of archives.
        var perArchiveKey = DurationHistory.Key(item.Config.Id, "details-per-archive");
        ArchivesProgress.Start(null, _services.Durations.Get(perArchiveKey) * count);
        var progress = new ViewModelProgress<double>(this, fraction => ArchivesProgress.Report(fraction));
        var details = await Task.Run(() => _services.BorgClient.ArchiveDetailsAsync(borg, location, count, access.Passphrase.Value,
            access.Ssh.Access, progress));
        if (details.Succeeded)
            _services.Durations.Record(perArchiveKey, ArchivesProgress.Elapsed / count);
        if (SelectedRepository?.Config.Id != item.Config.Id)
            return;
        if (!details.Succeeded)
        {
            ArchivesError = BorgTexts.Describe(details.Error!);
            UpdateArchivesStatus();
            return;
        }

        var byId = details.Value!.ToDictionary(archive => archive.Id);
        foreach (var archive in Archives)
            if (byId.TryGetValue(archive.Archive.Id, out var detailed))
                archive.SetDetails(detailed);
        SaveArchiveCache(item.Config.Id);
        UpdateArchivesStatus();
    }

    /// <summary>
    /// Keeps the archives for the next start and – for a service that keeps the archive list (BorgStudio Server, which
    /// cannot read the repository) – reports them if they changed since the last report (names, comments, details).
    /// </summary>
    private void SaveArchiveCache(Guid repositoryId)
    {
        IReadOnlyList<BorgArchive> archives = [.. Archives.Select(archive => archive.Archive)];
        _services.Archives.Save(repositoryId, archives);
        _ = Task.Run(async () =>
        {
            if (_services.Reports.AddArchiveList(repositoryId, archives, DateTimeOffset.Now))
                await _services.SendReportsAsync();
        });
    }

    private ArchiveItemViewModel NewArchiveItem(RepositoryItemViewModel item, BorgArchive archive)
    {
        // The job whose prefix fits best (the longest: "Docs-Photos-…" belongs to "Docs Photos", not "Docs"); a kept
        // archive still belongs to its job.
        var name = Core.Backups.BackupNames.Unkept(archive.Name);
        var jobName = _jobs.Where(job => job.RepositoryId == item.Config.Id)
            .Select(job => (job.Name, Prefix: ArchivePrefix(job.Name) + "-"))
            .Where(job => name.StartsWith(job.Prefix, StringComparison.Ordinal))
            .OrderByDescending(job => job.Prefix.Length)
            .Select(job => job.Name)
            .FirstOrDefault();
        return new ArchiveItemViewModel(archive, jobName) { Verification = ArchiveVerification.For(archive, item.LastVerdict, RestoreTestsByArchive(item)) };
    }

    /// <summary>The newest judged restore test of each archive of the repository's jobs, by archive name.</summary>
    private Dictionary<string, Core.Checks.RestoreTestRecord> RestoreTestsByArchive(RepositoryItemViewModel item)
    {
        var tests = new Dictionary<string, Core.Checks.RestoreTestRecord>();
        foreach (var job in _jobs.Where(job => job.RepositoryId == item.Config.Id))
            foreach (var record in RestoreTestStore.Get(job.Id))
                if (record.Archive is { } name && record.Outcome is Core.Checks.RestoreTestOutcome.Ok or Core.Checks.RestoreTestOutcome.Failed
                    && (!tests.TryGetValue(name, out var known) || known.Started < record.Started))
                    tests[name] = record;
        return tests;
    }

    /// <summary>After a check or restore test: the marks of the archives shown.</summary>
    internal void RefreshArchiveVerification(Guid repositoryId)
    {
        if (ListedRepository is not { } item || item.Config.Id != repositoryId)
            return;
        var tests = RestoreTestsByArchive(item);
        foreach (var archive in Archives)
            archive.Verification = ArchiveVerification.For(archive.Archive, item.LastVerdict, tests);
    }

    /// <summary>After a failed or cancelled check: the archives shown (from the cache) stay, with their status.</summary>
    private void RestoreArchivesStatus()
    {
        if (Archives.Count > 0)
            UpdateArchivesStatus();
        else
            ArchivesStatus = null;
    }

    private void UpdateArchivesStatus()
    {
        var detailed = Archives.Count(archive => archive.HasDetails);
        ArchivesStatus = Archives.Count == 0 ? Strings.ArchivesNone
            : detailed >= Archives.Count ? BorgTexts.Format(Strings.ArchivesCount, Archives.Count)
            : BorgTexts.Format(Strings.ArchivesCountWithDetails, Archives.Count, detailed);
        NotifyArchiveCommands();
    }
}

/// <summary>An archive in the "Archives" tab.</summary>
public sealed partial class ArchiveItemViewModel(BorgArchive archive, string? jobName) : ObservableObject
{
    /// <summary>The job the archive belongs to (by its name); <c>null</c> if none fits.</summary>
    public string? JobName => jobName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetails), nameof(DurationText), nameof(OriginalText), nameof(NewText), nameof(FilesText),
        nameof(Comment), nameof(HasComment))]
    public partial BorgArchive Archive { get; private set; } = archive;

    public string Name => Archive.Name;

    /// <summary>Kept for good: its job's clean-up leaves it alone ("keep-" in front of its name).</summary>
    public bool IsKept => Core.Backups.BackupNames.IsKept(Archive.Name);

    public string? Comment => Archive.Comment;

    public bool HasComment => Archive.Comment is not null;

    public bool HasDetails => Archive.Stats is not null;

    /// <summary>The job the archive comes from (by its name), if it is one of this repository's jobs.</summary>
    public string JobText => jobName ?? "–";

    public string StartText => Archive.Start == DateTimeOffset.MinValue
        ? "–"
        : Archive.Start.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public string DurationText => Archive.Duration is { } duration ? BorgTexts.Duration(duration) : "…";

    public string OriginalText => Archive.Stats is { } stats ? BorgTexts.Size(stats.OriginalSize) : "…";

    /// <summary>What only this archive takes up in the repository.</summary>
    public string NewText => Archive.Stats is { } stats ? BorgTexts.Size(stats.DeduplicatedSize) : "…";

    public string FilesText => Archive.Stats is { } stats ? stats.Files.ToString("N0", CultureInfo.CurrentCulture) : "…";

    /// <summary>The details borg worked out; the comment comes from the list if the details have none.</summary>
    public void SetDetails(BorgArchive detailed) => Archive = detailed.Comment is null ? detailed with { Comment = Archive.Comment } : detailed;

    // --- Checked and tested ---

    /// <summary>What the repository's last check and the restore tests say about this archive.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChecked), nameof(IsCheckDamaged), nameof(IsRestoreTested), nameof(IsRestoreTestFailed),
        nameof(CheckBadgeText), nameof(CheckBadgeTip), nameof(RestoreBadgeTip))]
    public partial ArchiveVerification Verification { get; set; } = ArchiveVerification.None;

    public bool IsChecked => Verification.Check is ArchiveCheckState.Checked or ArchiveCheckState.CheckedThoroughly;

    public bool IsCheckDamaged => Verification.Check == ArchiveCheckState.Damaged;

    public bool IsRestoreTested => Verification.RestoreTest?.Outcome == Core.Checks.RestoreTestOutcome.Ok;

    public bool IsRestoreTestFailed => Verification.RestoreTest?.Outcome == Core.Checks.RestoreTestOutcome.Failed;

    public string CheckBadgeText => Verification.Check == ArchiveCheckState.CheckedThoroughly ? Strings.ArchiveCheckedThoroughly : Strings.ArchiveChecked;

    public string CheckBadgeTip => Verification.CheckedAt is { } at
        ? BorgTexts.Format(Verification.Check switch
        {
            ArchiveCheckState.CheckedThoroughly => Strings.ArchiveCheckedThoroughlyTip,
            ArchiveCheckState.Damaged => Strings.ArchiveCheckDamagedTip,
            _ => Strings.ArchiveCheckedTip,
        }, at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
        : "";

    public string RestoreBadgeTip => Verification.RestoreTest is { } test
        ? BorgTexts.Format(test.Outcome == Core.Checks.RestoreTestOutcome.Ok ? Strings.ArchiveRestoreTestedTip : Strings.ArchiveRestoreTestFailedTip,
            test.Started.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
        : "";
}

public enum ArchiveCheckState
{
    /// <summary>Made after the last completed check, or never checked.</summary>
    None,

    /// <summary>There when the repository was last checked, and the check found nothing.</summary>
    Checked,

    /// <summary>As <see cref="Checked"/>, by a thorough check that read all data.</summary>
    CheckedThoroughly,

    /// <summary>The last completed check of the repository found damage.</summary>
    Damaged,
}

/// <summary>An archive's marks: the repository's last check that covered it, and its last restore test.</summary>
public sealed record ArchiveVerification(ArchiveCheckState Check, DateTimeOffset? CheckedAt, Core.Checks.RestoreTestRecord? RestoreTest)
{
    public static ArchiveVerification None { get; } = new(ArchiveCheckState.None, null, null);

    /// <param name="verdict">The repository's last completed check.</param>
    /// <param name="restoreTests">The newest test of each archive, by name.</param>
    public static ArchiveVerification For(BorgArchive archive, Core.Checks.CheckRecord? verdict,
        IReadOnlyDictionary<string, Core.Checks.RestoreTestRecord> restoreTests)
    {
        var check = verdict switch
        {
            null => ArchiveCheckState.None,
            { Outcome: Core.Checks.CheckOutcome.ProblemsFound } => ArchiveCheckState.Damaged,
            // Archives made after the check were not looked at (an archive whose time is unknown counts as older).
            _ when archive.Start > verdict.Started => ArchiveCheckState.None,
            { Depth: Core.Checks.CheckDepth.Full } => ArchiveCheckState.CheckedThoroughly,
            _ => ArchiveCheckState.Checked,
        };
        var test = restoreTests.GetValueOrDefault(archive.Name) is { Outcome: Core.Checks.RestoreTestOutcome.Ok or Core.Checks.RestoreTestOutcome.Failed } judged
            ? judged
            : null;
        return new ArchiveVerification(check, check == ArchiveCheckState.None ? null : verdict!.Started, test);
    }
}
