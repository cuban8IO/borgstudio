using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BorgStudio.Core.Backups;
using BorgStudio.Core.Borg;
using BorgStudio.Core.Checks;
using BorgStudio.Core.Plugins;
using BorgStudio.Plugins;

namespace BorgStudio.Core.Repositories;

/// <summary>
/// Reports of finished runs for providers that want them (<see cref="IRunReportReceiver"/>, e.g. BorgStudio Server). A
/// report is first written to a file of its own in <c>reports/</c> (so a run never waits for the network and nothing is
/// lost while the service is unreachable or the vault is locked), then <see cref="SendAsync"/> hands the waiting ones
/// over, oldest first. Shared by the window and scheduled runs in other processes.
/// </summary>
public sealed class RunReports(string directory, PluginCatalog plugins, RepositoryStore repositories)
{
    /// <summary>Reports kept while they cannot be delivered; the oldest go first.</summary>
    public const int Limit = 1000;

    private const string LockFile = ".sending";

    /// <summary>Per repository, a fingerprint of the archive list last queued: the same list is not sent again.</summary>
    private const string ListsDirectory = "lists";

    /// <summary>Per repository, a fingerprint of the jobs last handed over: the same jobs are not sent again.</summary>
    private const string JobsDirectory = "jobs";

    public static RunReports ForDataDirectory(string dataDirectory, PluginCatalog plugins, RepositoryStore repositories) =>
        new(Path.Combine(dataDirectory, "reports"), plugins, repositories);

    public string Directory => directory;

    /// <summary>The reports still waiting to be delivered (all repositories).</summary>
    public int Pending => Files().Count;

    /// <summary>Whether the repository's provider takes reports (only then is it worth listing archives for them).</summary>
    public bool Accepts(Guid repositoryId) => Receiver(repositoryId) is not null;

    /// <summary>
    /// Whether the repository's service tells about problems itself (BorgStudio Server): then BorgStudio sends no e-mail
    /// or webhook messages about them.
    /// </summary>
    public bool NotifiesCentrally(Guid repositoryId) => Receiver(repositoryId)?.Receiver.NotifiesAboutProblems == true;

    /// <summary>
    /// Hands each service the backup jobs of its repositories with their next scheduled time – only where they changed
    /// since they were last handed over. A service that cannot be reached gets them next time. Returns how many lists went
    /// out.
    /// </summary>
    public async Task<int> SyncJobsAsync(IReadOnlyList<BackupJob> jobs, DateTime now, CancellationToken cancellationToken = default)
    {
        var sent = 0;
        foreach (var repository in repositories.Load().Repositories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (plugins.FindRepositoryProvider(repository.ProviderId) is not IRunReportReceiver receiver)
                continue;
            List<RunReportJob> list = [.. jobs.Where(job => job.RepositoryId == repository.Id).OrderBy(job => job.Id).Select(job => JobOf(job, now))];
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(new { repository.ProviderValues, list }, RepositoryStore.JsonOptions))));
            var file = Path.Combine(directory, JobsDirectory, $"{repository.Id:N}.sha256");
            if (ReadText(file) == fingerprint)
                continue;
            try
            {
                await receiver.SendJobsAsync(new RunJobsRequest(repository.ProviderValues, list), cancellationToken);
                sent++;
            }
            catch (RunReportRejectedException)
            {
                // Not taken: not tried again until the jobs change.
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Unreachable, no credentials now, or a plugin's failure: next time.
                continue;
            }
            WriteText(file, fingerprint);
        }
        return sent;
    }

    /// <summary>
    /// Queues the repository's archives as BorgStudio listed them just now – unless the provider takes no reports, or the
    /// same list (with the same details) was queued last time. <c>true</c> if a report was queued.
    /// </summary>
    public bool AddArchiveList(Guid repositoryId, IReadOnlyList<BorgArchive> archives, DateTimeOffset now)
    {
        var list = ArchiveListOf(archives);
        if (!Accepts(repositoryId) || ListedBefore(repositoryId) == Fingerprint(list))
            return false;
        return Add(repositoryId, new RunReport(RunReportKind.Archives, RunReportOutcome.Succeeded, now, TimeSpan.Zero) { ArchiveList = list });
    }

    /// <summary>Queues a report if the repository's provider takes reports; <c>false</c> if it does not (nothing to do).</summary>
    public bool Add(Guid repositoryId, RunReport report)
    {
        if (Receiver(repositoryId) is null)
            return false;
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            // The name sorts by time; the GUID keeps reports of the same moment apart.
            var name = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.json";
            AtomicFile.WriteAllText(Path.Combine(directory, name), JsonSerializer.Serialize(new Entry(repositoryId, report), RepositoryStore.JsonOptions));
            if (report.ArchiveList is { } list)
                RememberList(repositoryId, list);
            foreach (var old in Files().SkipLast(Limit))
                TryDelete(old);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The run is done; only its report is missing.
            return false;
        }
    }

    /// <summary>
    /// Delivers the waiting reports, oldest first. A repository whose service is not reachable keeps its reports (in
    /// order) for the next time; the others go on. Returns how many were delivered. Another process sending at the same
    /// time: nothing happens here.
    /// </summary>
    public async Task<int> SendAsync(CancellationToken cancellationToken = default)
    {
        if (!System.IO.Directory.Exists(directory))
            return 0;
        FileStream? gate;
        try
        {
            gate = new FileStream(Path.Combine(directory, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return 0;
        }

        using (gate)
        {
            var sent = 0;
            var postponed = new HashSet<Guid>();
            foreach (var file in Files())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Read(file) is not { } entry)
                {
                    TryDelete(file);
                    continue;
                }
                if (postponed.Contains(entry.RepositoryId))
                    continue;
                if (Receiver(entry.RepositoryId) is not { } target)
                {
                    // The repository is gone or no longer at such a service.
                    TryDelete(file);
                    continue;
                }

                try
                {
                    await target.Receiver.SendReportAsync(new RunReportRequest(target.Repository.ProviderValues, entry.Report), cancellationToken);
                    TryDelete(file);
                    sent++;
                }
                catch (RunReportRejectedException)
                {
                    TryDelete(file);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Unreachable, no credentials now, or a plugin's failure: later, in the same order.
                    postponed.Add(entry.RepositoryId);
                }
            }
            return sent;
        }
    }

    private string ListFile(Guid repositoryId) => Path.Combine(directory, ListsDirectory, $"{repositoryId:N}.sha256");

    private string? ListedBefore(Guid repositoryId) => ReadText(ListFile(repositoryId));

    // Then the same list may go once more.
    private void RememberList(Guid repositoryId, IReadOnlyList<ReportedArchive> list) => WriteText(ListFile(repositoryId), Fingerprint(list));

    private static string? ReadText(string file)
    {
        try
        {
            return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Remembers a fingerprint; if that fails, the same thing is only sent once more.</summary>
    private static void WriteText(string file, string text)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            AtomicFile.WriteAllText(file, text);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Fingerprint(IReadOnlyList<ReportedArchive> list) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(list, RepositoryStore.JsonOptions))));

    private (RepositoryConfig Repository, IRunReportReceiver Receiver)? Receiver(Guid repositoryId) =>
        repositories.Load().Repositories.FirstOrDefault(repository => repository.Id == repositoryId) is { } repository
        && plugins.FindRepositoryProvider(repository.ProviderId) is IRunReportReceiver receiver
            ? (repository, receiver)
            : null;

    private List<string> Files()
    {
        try
        {
            return System.IO.Directory.Exists(directory)
                ? [.. System.IO.Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal)]
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static Entry? Read(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Entry>(File.ReadAllText(file), RepositoryStore.JsonOptions);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record Entry(Guid RepositoryId, RunReport Report);

    // --- What the runs become ---

    /// <summary>The archives as a report lists them (newest first, as borg's list was read).</summary>
    public static IReadOnlyList<ReportedArchive> ArchiveListOf(IEnumerable<BorgArchive> archives) =>
        [.. archives.Select(archive => new ReportedArchive(archive.Id, archive.Name, archive.Start)
        {
            Hostname = archive.Hostname,
            Username = archive.Username,
            Comment = archive.Comment,
            Duration = archive.Duration,
            OriginalSize = archive.Stats?.OriginalSize,
            CompressedSize = archive.Stats?.CompressedSize,
            Files = archive.Stats?.Files,
        })];

    /// <summary>
    /// A job as a service watches it: its next scheduled time after <paramref name="now"/> (local time, none if it runs
    /// only by hand) and its days without a backup before it counts as overdue (0: not watched).
    /// </summary>
    public static RunReportJob JobOf(BackupJob job, DateTime now) =>
        new(job.Id.ToString(), job.Name,
            job.IsScheduled && ScheduleCalendar.Next(job.Schedules, now) is { } next ? new DateTimeOffset(DateTime.SpecifyKind(next, DateTimeKind.Unspecified)) : null,
            Math.Clamp(job.OverdueDays, 0, 365));

    /// <summary>A backup (not one that never started), the repository's figures and (if listed) its archives afterwards.</summary>
    /// <param name="job">The job it belongs to, with its next scheduled time (<see cref="JobOf"/>).</param>
    public static RunReport? FromBackup(BackupRunSummary run, Storage.RepositoryStats? repository, IReadOnlyList<BorgArchive>? archives = null,
        RunReportJob? job = null) =>
        run.Outcome == BackupOutcome.Skipped
            ? null
            : new RunReport(RunReportKind.Backup, Outcome(run.Outcome), run.Started, run.Duration)
            {
                ArchiveName = run.ArchiveName,
                OriginalSize = run.OriginalSize,
                CompressedSize = run.CompressedSize > 0 ? run.CompressedSize : null,
                DeduplicatedSize = run.DeduplicatedSize,
                Files = run.Files,
                TotalSize = repository?.TotalSize,
                TotalCompressedSize = repository?.TotalCompressedSize,
                UniqueCompressedSize = repository?.UniqueCompressedSize,
                Message = run.Message,
                Archives = archives?.Count,
                ArchiveList = archives is null ? null : ArchiveListOf(archives),
                Job = job,
            };

    public static RunReport FromCheck(CheckRecord check) =>
        new(RunReportKind.Check, check.Outcome switch
        {
            CheckOutcome.Ok => RunReportOutcome.Succeeded,
            CheckOutcome.Repaired => RunReportOutcome.Warnings,
            CheckOutcome.Cancelled => RunReportOutcome.Cancelled,
            _ => RunReportOutcome.Failed,
        }, check.Started, check.Duration)
        {
            Message = check.Error ?? check.Messages.FirstOrDefault(),
        };

    /// <summary>A prune or compact by itself (<paramref name="error"/>: why it failed).</summary>
    public static RunReport Cleanup(RunReportKind kind, DateTimeOffset started, TimeSpan duration, bool cancelled, string? error) =>
        new(kind, cancelled ? RunReportOutcome.Cancelled : error is null ? RunReportOutcome.Succeeded : RunReportOutcome.Failed, started, duration)
        {
            Message = error,
        };

    private static RunReportOutcome Outcome(BackupOutcome outcome) => outcome switch
    {
        BackupOutcome.Succeeded => RunReportOutcome.Succeeded,
        BackupOutcome.Warnings => RunReportOutcome.Warnings,
        BackupOutcome.Cancelled => RunReportOutcome.Cancelled,
        BackupOutcome.Skipped => RunReportOutcome.Skipped,
        _ => RunReportOutcome.Failed,
    };
}
