namespace BorgStudio.Plugins;

/// <summary>
/// Optional for an <see cref="IRepositoryProvider"/> whose service wants to know what BorgStudio did with a repository
/// (e.g. a server keeping statistics). After every backup, check, prune and compact BorgStudio queues a
/// <see cref="RunReport"/> and hands it over; what cannot be delivered now is tried again later, in order.
/// </summary>
public interface IRunReportReceiver
{
    /// <summary>Delivers one report.</summary>
    /// <exception cref="RepositoryUnavailableException">Not now (service unreachable, no credentials yet): kept and tried again later.</exception>
    /// <exception cref="RunReportRejectedException">The service will never take this report (e.g. the repository is gone there): dropped.</exception>
    Task SendReportAsync(RunReportRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the service tells the user about problems itself (failed and overdue backups, storage): BorgStudio then sends
    /// no e-mail or webhook messages about them for the repository – only the desktop notification.
    /// </summary>
    bool NotifiesAboutProblems => false;

    /// <summary>
    /// Tells the service which backup jobs of this computer write into the repository, with their next scheduled time (all
    /// of them: jobs it knew and that are not listed are gone). Sent when they change.
    /// </summary>
    /// <exception cref="RepositoryUnavailableException">Not now: tried again later.</exception>
    /// <exception cref="RunReportRejectedException">The service will never take it (e.g. the repository is gone there).</exception>
    Task SendJobsAsync(RunJobsRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The backup jobs of a repository to hand over.</summary>
public sealed record RunJobsRequest(IReadOnlyDictionary<string, string> Values, IReadOnlyList<RunReportJob> Jobs);

/// <summary>A backup job as a service watches it.</summary>
/// <param name="Id">BorgStudio's id of the job.</param>
/// <param name="NextRunAt">Its next scheduled time; <c>null</c>: started by hand only.</param>
/// <param name="OverdueDays">Report it when it has not backed up for this many days; 0: never.</param>
public sealed record RunReportJob(string Id, string Name, DateTimeOffset? NextRunAt, int OverdueDays);

/// <summary>A report to deliver.</summary>
/// <param name="Values">The repository's provider values (keyed by <see cref="ProviderField.Key"/>).</param>
/// <param name="Report">The run.</param>
public sealed record RunReportRequest(IReadOnlyDictionary<string, string> Values, RunReport Report);

/// <summary>The service refuses a report for good; it is not sent again.</summary>
public sealed class RunReportRejectedException(string message) : Exception(message);

/// <summary>What ran.</summary>
public enum RunReportKind
{
    /// <summary><c>borg create</c>.</summary>
    Backup,

    /// <summary><c>borg check</c> (or a repair).</summary>
    Check,

    /// <summary><c>borg prune</c>.</summary>
    Prune,

    /// <summary><c>borg compact</c>.</summary>
    Compact,

    /// <summary>
    /// No run: the repository's archives as BorgStudio listed them just now (<see cref="RunReport.ArchiveList"/>), e.g.
    /// after archives were deleted or renamed, or when the window showed them. Sent only when the list changed.
    /// </summary>
    Archives,
}

/// <summary>How it ended.</summary>
public enum RunReportOutcome
{
    /// <summary>Done without problems.</summary>
    Succeeded,

    /// <summary>Done, with warnings (e.g. unreadable files, a repair).</summary>
    Warnings,

    /// <summary>Did not work (or the check found damage).</summary>
    Failed,

    /// <summary>Stopped by the user.</summary>
    Cancelled,

    /// <summary>Did not start.</summary>
    Skipped,
}

/// <summary>One run and what borg said about it; sizes in bytes, <c>null</c> where borg gave no figure.</summary>
public sealed record RunReport(RunReportKind Kind, RunReportOutcome Outcome, DateTimeOffset StartedAt, TimeSpan Duration)
{
    /// <summary>The archive a backup created.</summary>
    public string? ArchiveName { get; init; }

    /// <summary>The new archive's size as on disk.</summary>
    public long? OriginalSize { get; init; }

    /// <summary>The new archive's size, compressed.</summary>
    public long? CompressedSize { get; init; }

    /// <summary>What the new archive added to the repository.</summary>
    public long? DeduplicatedSize { get; init; }

    /// <summary>Files in the new archive.</summary>
    public long? Files { get; init; }

    /// <summary>Archives in the repository afterwards.</summary>
    public int? Archives { get; init; }

    /// <summary>All archives together, as on disk.</summary>
    public long? TotalSize { get; init; }

    /// <summary>All archives together, compressed.</summary>
    public long? TotalCompressedSize { get; init; }

    /// <summary>What the repository takes up (each chunk once, compressed).</summary>
    public long? UniqueCompressedSize { get; init; }

    /// <summary>Why it failed, or the first warning.</summary>
    public string? Message { get; init; }

    /// <summary>All archives of the repository afterwards, newest first; <c>null</c> if BorgStudio did not list them.</summary>
    public IReadOnlyList<ReportedArchive>? ArchiveList { get; init; }

    /// <summary>The backup job the run belongs to (backups), with its next scheduled time after this run.</summary>
    public RunReportJob? Job { get; init; }
}

/// <summary>
/// An archive as <c>borg list</c> gave it; duration, sizes and files only where BorgStudio had loaded them
/// (<c>borg info</c>, done for the newest archives only).
/// </summary>
/// <param name="Id">borg's archive id (64 hexadecimal characters); it stays when the archive is renamed.</param>
public sealed record ReportedArchive(string Id, string Name, DateTimeOffset Start)
{
    /// <summary>The computer and user that created the archive, as borg recorded them.</summary>
    public string? Hostname { get; init; }

    public string? Username { get; init; }

    public string? Comment { get; init; }

    public TimeSpan? Duration { get; init; }

    /// <summary>Size of the files in it.</summary>
    public long? OriginalSize { get; init; }

    public long? CompressedSize { get; init; }

    public long? Files { get; init; }
}
