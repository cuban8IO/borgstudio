using System.Globalization;
using BorgStudio.App.Resources;
using BorgStudio.Core.Backups;
using BorgStudio.Core.Borg;
using BorgStudio.Core.Progress;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BorgStudio.App.ViewModels;

/// <summary>
/// The list of running tasks in the status bar: what the window and the background work on (with progress and the time
/// still to go), what waits in the queue, and what the system's task scheduler runs in processes of its own.
/// </summary>
public partial class MainViewModel
{
    private RunningTasksViewModel? _tasks;

    public RunningTasksViewModel Tasks => _tasks ??= CreateTasks();

    private RunningTasksViewModel CreateTasks()
    {
        var tasks = new RunningTasksViewModel();
        // The window's own waits that are not bound to a repository operation.
        tasks.Track(ProgressTask(Strings.TaskArchives, null, ArchivesProgress, () => ShowDetails(ArchivesTab)));
        tasks.Track(ProgressTask(Strings.TaskMount, null, MountProgress, () => ShowDetails(ArchivesTab)));
        return tasks;
    }

    /// <summary>A task following <paramref name="progress"/>: shown while it is active, cancelled through it.</summary>
    internal static RunningTaskViewModel ProgressTask(string title, string? detail, ProgressViewModel progress, Action? show) =>
        new(title, detail, RunningTaskState.Running,
            () => new TaskProgress(progress.IsActive, progress.IsIndeterminate ? null : progress.Fraction, progress.SummaryText,
                progress.Remaining, progress.CanCancel),
            () => progress.CancelCommand.Execute(null), show, progress);

    /// <summary>A backup (or clean-up, restore test) with its card.</summary>
    private RunningTaskViewModel BackupTask(BackupRunViewModel run, BackupJob job) =>
        new(run.Title, RepositoryName(job.RepositoryId), RunningTaskState.Running, () =>
            {
                var phase = run.PhaseProgress;
                return run.IsBackupPhase
                    ? new TaskProgress(run.IsRunning, run.IsIndeterminate ? null : run.Fraction,
                        $"{run.StatusText} · {run.RemainingText}", run.Remaining, !run.IsCancelling)
                    : new TaskProgress(run.IsRunning, phase.IsIndeterminate ? null : phase.Fraction,
                        phase.SummaryText.Length > 0 ? $"{run.StatusText} · {phase.SummaryText}" : run.StatusText, phase.Remaining,
                        !run.IsCancelling);
            },
            () => CancelBackupCommand.Execute(null), () => ShowJob(job.RepositoryId, job.Id), run, run.PhaseProgress);

    /// <summary>The work of a window (restore, export, search …): "Anzeigen" brings the window to the front.</summary>
    private RunningTaskViewModel WindowTask(string title, string? detail, ProgressViewModel progress, object window) =>
        ProgressTask(title, detail, progress, () => _services.Dialogs.BringToFront(window));

    private string? RepositoryName(Guid repositoryId) => Repositories.FirstOrDefault(item => item.Config.Id == repositoryId)?.Name;

    /// <summary>Shows a repository (and, with <paramref name="jobId"/>, the job in its jobs tab).</summary>
    internal void ShowJob(Guid repositoryId, Guid? jobId = null)
    {
        if (Repositories.FirstOrDefault(item => item.Config.Id == repositoryId) is not { } repository)
            return;
        SelectedRepository = repository;
        if (jobId is not { } id)
            return;
        SelectedDetailsTab = JobsTab;
        SelectedJob = RepositoryJobs.FirstOrDefault(item => item.Job.Id == id);
    }

    private void ShowDetails(int tab)
    {
        if (SelectedRepository is not null)
            SelectedDetailsTab = tab;
    }

    // --- The queue (background mode): queued runs and checks, runs a condition holds back ---

    private string _waitingKey = "";

    /// <summary>Follows the queue; called whenever it changes.</summary>
    private void RefreshWaitingTasks()
    {
        var queuedJobs = _dueJobs.Select(queued => queued.JobId).Distinct().ToList();
        var held = _conditionWaits.Where(wait => !queuedJobs.Contains(wait.Key)).ToList();
        var checks = _dueChecks.Distinct().ToList();
        var key = string.Join(",", queuedJobs) + "|" + string.Join(",", held.Select(wait => $"{wait.Key}@{wait.Value.RetryAt:O}"))
                  + "|" + string.Join(",", checks);
        if (key == _waitingKey)
            return;
        _waitingKey = key;

        var waiting = new List<RunningTaskViewModel>();
        foreach (var jobId in queuedJobs)
            if (_jobs.FirstOrDefault(job => job.Id == jobId) is { } job)
                waiting.Add(RunningTaskViewModel.Fixed(BorgTexts.Format(Strings.TaskBackup, job.Name), RepositoryName(job.RepositoryId),
                    RunningTaskState.Waiting, Strings.TaskQueued, () => RemoveQueuedJob(job.Id), () => ShowJob(job.RepositoryId, job.Id)));
        foreach (var (jobId, (retryAt, _)) in held)
            if (_jobs.FirstOrDefault(job => job.Id == jobId) is { } job)
                waiting.Add(RunningTaskViewModel.Fixed(BorgTexts.Format(Strings.TaskBackup, job.Name), RepositoryName(job.RepositoryId),
                    RunningTaskState.Waiting,
                    BorgTexts.Format(Strings.TaskWaiting, _waitReasons.TryGetValue(jobId, out var reason) ? BorgTexts.SkipReason(reason) : Strings.TaskWaitingCondition,
                        retryAt.ToString("t", CultureInfo.CurrentCulture)),
                    () => StopWaiting(job.Id), () => ShowJob(job.RepositoryId, job.Id)));
        foreach (var repositoryId in checks)
            if (RepositoryName(repositoryId) is { } name)
                waiting.Add(RunningTaskViewModel.Fixed(BorgTexts.Format(Strings.TaskCheck, name), null, RunningTaskState.Waiting,
                    Strings.TaskQueued, () => RemoveQueuedCheck(repositoryId), () => ShowJob(repositoryId)));
        Tasks.SetWaiting(waiting);
    }

    /// <summary>Why a held back run waits (for the list).</summary>
    private readonly Dictionary<Guid, BackupSkipReason> _waitReasons = [];

    /// <summary>Takes a queued run out of the queue (a waiting webhook call learns it did not run).</summary>
    private void RemoveQueuedJob(Guid jobId)
    {
        var keep = _dueJobs.Where(queued => queued.JobId != jobId).ToList();
        _dueJobs.Clear();
        foreach (var queued in keep)
            _dueJobs.Enqueue(queued);
        FinishWaiters(jobId, null);
        RaiseBackgroundStateChanged();
    }

    /// <summary>A run held back by a condition is not tried again (until the job's next time).</summary>
    private void StopWaiting(Guid jobId)
    {
        _conditionWaits.Remove(jobId);
        _waitReasons.Remove(jobId);
        RaiseBackgroundStateChanged();
    }

    private void RemoveQueuedCheck(Guid repositoryId)
    {
        var keep = _dueChecks.Where(queued => queued != repositoryId).ToList();
        _dueChecks.Clear();
        foreach (var queued in keep)
            _dueChecks.Enqueue(queued);
        RaiseBackgroundStateChanged();
    }

    // --- Runs of the system's task scheduler (other processes) ---

    private IReadOnlyList<RunMarker> _otherRuns = [];

    /// <summary>
    /// Backups of other processes the window follows like its own runs: their progress comes with their markers. Keyed by
    /// process and start, so a new run of the same job is a new one.
    /// </summary>
    private readonly Dictionary<(int Process, DateTimeOffset Started), ElsewhereRun> _elsewhereRuns = [];

    private sealed record ElsewhereRun(RunMarker Marker, BackupRunViewModel Run);

    /// <summary>Another process (the system's task scheduler) works on the repository now: borg would only wait for its lock.</summary>
    private bool IsWorkedOnElsewhere(Guid repositoryId) =>
        _otherRuns.Any(marker => marker.RepositoryId == repositoryId && marker.Waiting is null);

    /// <summary>Looks at the runs other BorgStudio processes left word of; called every few seconds.</summary>
    public void RefreshOtherRuns()
    {
        IReadOnlyList<RunMarker> markers;
        try
        {
            markers = RunMarkers.ForDataDirectory(_services.Jobs.DataDirectory).Others();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        // Backups that work (not wait) are followed with their progress; those that ended added an archive.
        var followed = new HashSet<(int, DateTimeOffset)>();
        foreach (var marker in markers)
            if (Follow(marker) is { } key)
                followed.Add(key);
        foreach (var (key, ended) in _elsewhereRuns.Where(entry => !followed.Contains(entry.Key)).ToList())
        {
            _elsewhereRuns.Remove(key);
            OtherRunEnded(ended.Marker);
        }

        // The list changes only when runs come, go or start waiting – not with their progress.
        var shown = markers.Select(marker => marker with { Progress = null }).ToList();
        if (shown.SequenceEqual(_otherRuns))
            return;
        var repositories = _otherRuns.Concat(shown).Select(marker => marker.RepositoryId).OfType<Guid>().ToHashSet();
        _otherRuns = shown;
        Tasks.SetElsewhere(shown.Select(ElsewhereTask));
        RefreshArchiveInProgress();
        NotifyArchiveCommands();
        // The shown repository is free again: its archives are checked now (borg would have waited for the other process).
        if (SelectedRepository?.Config.Id is { } selected && repositories.Contains(selected) && !IsWorkedOnElsewhere(selected))
            _ = EnsureArchivesAsync();
    }

    /// <summary>Follows a backup of another process; <c>null</c> if it is not one the window can follow (a check, a wait).</summary>
    private (int, DateTimeOffset)? Follow(RunMarker marker)
    {
        if (marker is not { Kind: RunMarkerKind.Backup, Waiting: null, JobId: { } jobId }
            || _jobs.FirstOrDefault(job => job.Id == jobId) is not { } job)
            return null;
        var key = (marker.ProcessId, marker.Started);
        if (!_elsewhereRuns.TryGetValue(key, out var entry))
        {
            var created = new BackupRunViewModel(job, started: marker.Started);
            // The total to expect, as for the window's own runs: what the last run read.
            if (job.LastRun is { Outcome: BackupOutcome.Succeeded or BackupOutcome.Warnings, OriginalSize: > 0 } last)
                created.SetEstimate(last.OriginalSize);
            entry = new ElsewhereRun(marker, created);
            _elsewhereRuns[key] = entry;
        }
        var run = entry.Run;
        if (marker.Progress is { } progress)
        {
            var phase = Phase(progress.Phase);
            if (phase == RunPhase.Backup)
            {
                if (run.Phase != RunPhase.Backup || run.OriginalSize != progress.OriginalSize || run.Files != progress.Files)
                    run.Report(new BorgCreateProgress(progress.OriginalSize, 0, progress.DeduplicatedSize, progress.Files, progress.Path));
            }
            else
            {
                if (run.Phase != phase)
                    run.StartPhase(phase, progress.PhaseExpected);
                if (progress.PhaseFraction is { } fraction)
                    run.ReportPhase(fraction);
            }
        }
        run.Tick();
        return key;
    }

    /// <summary>A backup of another process ended: its outcome is in the job's file, its archive in the repository.</summary>
    private void OtherRunEnded(RunMarker marker)
    {
        if (marker.JobId is { } jobId && _services.Jobs.Load().FirstOrDefault(job => job.Id == jobId)?.LastRun is { } last)
        {
            var index = _jobs.FindIndex(job => job.Id == jobId);
            if (index >= 0 && (_jobs[index].LastRun is not { } known || last.Started > known.Started))
            {
                _jobs[index] = _jobs[index] with { LastRun = last };
                RefreshRepositoryJobs();
            }
        }
        if (marker.RepositoryId is not { } repositoryId)
            return;
        ArchivesChanged(repositoryId);
        RefreshChecks(repositoryId);
        RefreshStorage(repositoryId);
    }

    /// <summary>A run of another process in the list: a followed backup with its progress, otherwise what it does.</summary>
    private RunningTaskViewModel ElsewhereTask(RunMarker marker)
    {
        var title = BorgTexts.Format(marker.Kind == RunMarkerKind.Check ? Strings.TaskCheck : Strings.TaskBackup, marker.Name);
        var since = BorgTexts.Format(Strings.TaskElsewhere, marker.Started.ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
        var detail = marker.Kind == RunMarkerKind.Backup && marker.RepositoryId is { } repositoryId ? RepositoryName(repositoryId) : null;
        // A backup shows the archive it creates; a check its repository.
        Action? show = marker.RepositoryId is not { } shown ? null
            : marker.Kind == RunMarkerKind.Backup ? () => ShowArchives(shown)
            : () => ShowJob(shown);
        if (marker.Waiting is null && _elsewhereRuns.TryGetValue((marker.ProcessId, marker.Started), out var entry))
        {
            var run = entry.Run;
            return new RunningTaskViewModel(title, detail, RunningTaskState.Elsewhere, () =>
                {
                    var phase = run.PhaseProgress;
                    return run.IsBackupPhase
                        ? new TaskProgress(true, run.IsIndeterminate ? null : run.Fraction, $"{since} · {run.RemainingText}", run.Remaining)
                        : new TaskProgress(true, phase.IsIndeterminate ? null : phase.Fraction,
                            phase.SummaryText.Length > 0 ? $"{since} · {run.StatusText} · {phase.SummaryText}" : $"{since} · {run.StatusText}",
                            phase.Remaining);
                },
                show: show, sources: [run, run.PhaseProgress]);
        }
        var status = marker.Waiting is { } waiting ? BorgTexts.Format(Strings.TaskElsewhereWaiting, waiting) : since;
        return RunningTaskViewModel.Fixed(title, detail, RunningTaskState.Elsewhere, status, show: show);
    }

    /// <summary>Shows a repository's archives (a backup of another process creates one there).</summary>
    internal void ShowArchives(Guid repositoryId)
    {
        if (Repositories.FirstOrDefault(item => item.Config.Id == repositoryId) is not { } repository)
            return;
        SelectedRepository = repository;
        SelectedDetailsTab = ArchivesTab;
    }

    // --- The archive being created in the shown repository ---

    /// <summary>
    /// The backup creating an archive in the shown repository now: the window's own, or one the system's task scheduler
    /// runs; <c>null</c> if none.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchiveInProgress))]
    public partial BackupRunViewModel? ArchiveInProgress { get; private set; }

    public bool HasArchiveInProgress => ArchiveInProgress is not null;

    /// <summary>"Aufgabenplanung · läuft seit 00:15" for a run of the task scheduler; <c>null</c> for the window's own.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchiveInProgressSource))]
    public partial string? ArchiveInProgressSource { get; private set; }

    public bool HasArchiveInProgressSource => ArchiveInProgressSource is not null;

    /// <summary>"Neues Archiv wird erstellt – Dokumente".</summary>
    public string ArchiveInProgressTitle => ArchiveInProgress is { } run ? BorgTexts.Format(Strings.ArchiveInProgressTitle, run.JobName) : "";

    partial void OnArchiveInProgressChanged(BackupRunViewModel? value) => OnPropertyChanged(nameof(ArchiveInProgressTitle));

    private void RefreshArchiveInProgress()
    {
        var repositoryId = SelectedRepository?.Config.Id;
        if (IsBackupRunning && CurrentBackup is { IsCleanupOnly: false, IsRestoreTestOnly: false } own
            && _jobs.FirstOrDefault(job => job.Id == own.JobId)?.RepositoryId == repositoryId)
        {
            ArchiveInProgress = own;
            ArchiveInProgressSource = null;
            return;
        }
        var elsewhere = _elsewhereRuns.Values.Where(entry => entry.Marker.RepositoryId == repositoryId)
            .OrderBy(entry => entry.Marker.Started).FirstOrDefault();
        ArchiveInProgress = elsewhere?.Run;
        ArchiveInProgressSource = elsewhere is null ? null
            : BorgTexts.Format(Strings.TaskElsewhere, elsewhere.Marker.Started.ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
    }
}
