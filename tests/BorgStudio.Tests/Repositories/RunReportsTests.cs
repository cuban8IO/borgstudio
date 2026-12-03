using BorgStudio.Core.Backups;
using BorgStudio.Core.Borg;
using BorgStudio.Core.Checks;
using BorgStudio.Core.Plugins;
using BorgStudio.Core.Repositories;
using BorgStudio.Plugins;
using BorgStudio.Tests.TestSupport;

namespace BorgStudio.Tests.Repositories;

/// <summary>Reports of runs for providers that want them: queued in files, delivered in order, kept while they cannot go.</summary>
public sealed class RunReportsTests : IDisposable
{
    private readonly TestServices _test = new();
    private readonly ReportingProvider _provider = new();
    private readonly RunReports _reports;
    private readonly RepositoryConfig _repository;
    private readonly RepositoryConfig _other;

    public RunReportsTests()
    {
        Directory.CreateDirectory(_test.Directory.Combine("repo"));
        _repository = Repository("Server", "reporting");
        _other = Repository("Other", "reporting");
        var local = Repository("Local", "local");
        _test.Store.Save([_repository, _other, local]);
        _reports = RunReports.ForDataDirectory(_test.Directory.Path, PluginCatalog.Load([new ReportingPlugin(_provider)], "no-plugins-here"), _test.Store);
    }

    public void Dispose() => _test.Dispose();

    /// <summary>The fake provider tells repositories apart by the id in their values.</summary>
    private RepositoryConfig Repository(string name, string provider)
    {
        var id = Guid.NewGuid();
        return new RepositoryConfig
        {
            Id = id,
            Name = name,
            ProviderId = provider,
            ProviderValues = new Dictionary<string, string> { ["path"] = _test.Directory.Combine("repo"), ["id"] = id.ToString() },
            EncryptionMode = "repokey-blake2",
        };
    }

    private static RunReport Report(RunReportKind kind, int minute) =>
        new(kind, RunReportOutcome.Succeeded, new DateTimeOffset(2026, 11, 25, 10, minute, 0, TimeSpan.Zero), TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Reports_wait_per_repository_and_go_in_order()
    {
        Assert.True(_reports.Add(_repository.Id, Report(RunReportKind.Backup, 0)));
        Assert.True(_reports.Add(_other.Id, Report(RunReportKind.Check, 1)));
        Assert.True(_reports.Add(_repository.Id, Report(RunReportKind.Prune, 2)));
        // Providers without reports, and unknown repositories: nothing queued.
        Assert.False(_reports.Add(_test.Store.Load().Repositories.Single(r => r.Name == "Local").Id, Report(RunReportKind.Backup, 3)));
        Assert.False(_reports.Add(Guid.NewGuid(), Report(RunReportKind.Backup, 3)));
        Assert.Equal(3, _reports.Pending);

        // The first repository's service is down: its reports wait (in order), the other one's go.
        _provider.Unavailable.Add(_repository.Id);
        Assert.Equal(1, await _reports.SendAsync());
        Assert.Equal([(_other.Id, RunReportKind.Check)], _provider.Received);
        Assert.Equal(2, _reports.Pending);

        _provider.Unavailable.Clear();
        Assert.Equal(2, await _reports.SendAsync());
        Assert.Equal([RunReportKind.Backup, RunReportKind.Prune], _provider.Received.Skip(1).Select(received => received.Kind));
        Assert.Equal(0, _reports.Pending);
    }

    [Fact]
    public async Task Refused_reports_and_those_of_removed_repositories_are_dropped()
    {
        _reports.Add(_repository.Id, Report(RunReportKind.Backup, 0));
        _reports.Add(_other.Id, Report(RunReportKind.Backup, 1));
        _provider.Rejected.Add(_repository.Id);
        _test.Store.Save([_repository]);

        Assert.Equal(0, await _reports.SendAsync());

        Assert.Equal(0, _reports.Pending);
        Assert.Empty(_provider.Received);
    }

    [Fact]
    public void Only_the_newest_reports_are_kept()
    {
        for (var i = 0; i < RunReports.Limit + 5; i++)
            _reports.Add(_repository.Id, Report(RunReportKind.Check, i % 60));
        Assert.Equal(RunReports.Limit, _reports.Pending);
    }

    [Fact]
    public async Task A_backup_with_clean_up_reports_backup_prune_and_compact()
    {
        _test.Borg.Archives.Add(("Docs-host-2026-11-01T10:00:00", new DateTime(2026, 11, 1, 10, 0, 0)));
        _test.Borg.Archives.Add(("Docs-host-2026-11-02T10:00:00", new DateTime(2026, 11, 2, 10, 0, 0)));
        _test.Borg.Archives.Add(("Docs-host-2026-11-03T10:00:00", new DateTime(2026, 11, 3, 10, 0, 0)));
        Directory.CreateDirectory(_test.Directory.Combine("Docs"));
        var job = new BackupJob
        {
            Id = Guid.NewGuid(),
            Name = "Docs",
            RepositoryId = _repository.Id,
            Sources = [_test.Directory.Combine("Docs")],
            Retention = new RetentionPolicy { Daily = 1 },
        };
        _test.Jobs.Save([job]);
        var runner = new BackupRunner(_test.Services.BorgClient, _test.Jobs, _test.Durations, error => error.ToString(), reports: _reports);

        var result = await runner.RunAsync(new BackupRunRequest(FakeBorg.Installation, new RepositoryLocation(_test.Directory.Combine("repo")), job, "pw", null));

        Assert.Equal(BackupOutcome.Succeeded, result.Summary.Outcome);
        Assert.Equal(3, await _reports.SendAsync());
        Assert.Equal([RunReportKind.Prune, RunReportKind.Compact, RunReportKind.Backup], _provider.Received.Select(received => received.Kind));
        var backup = _provider.Reports[^1];
        Assert.Equal(result.Summary.ArchiveName, backup.ArchiveName);
        Assert.Equal(result.Repository?.UniqueCompressedSize, backup.UniqueCompressedSize);
        // The job it belongs to (run by hand only: no next time).
        Assert.Equal(new RunReportJob(job.Id.ToString(), "Docs", null, 0), backup.Job);

        // With the archives afterwards (the server cannot list them itself): the new one, and only what prune kept.
        var location = new RepositoryLocation(_test.Directory.Combine("repo"));
        var listed = (await _test.Services.BorgClient.ListArchivesAsync(FakeBorg.Installation, location, "pw")).Value!;
        Assert.Equal(listed.Select(archive => archive.Name), backup.ArchiveList!.Select(archive => archive.Name));
        Assert.Contains(result.Summary.ArchiveName, backup.ArchiveList!.Select(archive => archive.Name));
        Assert.Equal(listed.Count, backup.Archives);
        // The window listing the same archives afterwards sends nothing new.
        Assert.False(_reports.AddArchiveList(_repository.Id, listed, DateTimeOffset.Now));
    }

    [Fact]
    public async Task Archive_lists_go_only_when_they_changed()
    {
        var now = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        IReadOnlyList<BorgArchive> list =
        [
            new("Docs-2", new string('b', 64), now) { Hostname = "nb", Username = "me", Comment = "before the update" },
            new("Docs-1", new string('a', 64), now.AddDays(-1)) { Hostname = "nb", Username = "me" },
        ];
        var local = _test.Store.Load().Repositories.Single(r => r.Name == "Local").Id;

        Assert.True(_reports.AddArchiveList(_repository.Id, list, now));
        Assert.False(_reports.AddArchiveList(_repository.Id, list, now.AddMinutes(1)));
        Assert.True(_reports.AddArchiveList(_other.Id, list, now));
        Assert.False(_reports.AddArchiveList(local, list, now));
        // Details loaded for the newest: that is news.
        IReadOnlyList<BorgArchive> detailed = [list[0] with { Duration = TimeSpan.FromSeconds(9), Stats = new BorgArchiveStats(5000, 3000, 100, 4) }, list[1]];
        Assert.True(_reports.AddArchiveList(_repository.Id, detailed, now.AddMinutes(2)));

        Assert.Equal(3, await _reports.SendAsync());
        Assert.All(_provider.Received, received => Assert.Equal(RunReportKind.Archives, received.Kind));
        var sent = _provider.Reports[^1].ArchiveList!;
        Assert.Equal(new ReportedArchive(new string('b', 64), "Docs-2", now)
        {
            Hostname = "nb", Username = "me", Comment = "before the update", Duration = TimeSpan.FromSeconds(9), OriginalSize = 5000, CompressedSize = 3000, Files = 4,
        }, sent[0]);
        Assert.Null(sent[1].OriginalSize);
    }

    [Fact]
    public async Task Jobs_go_to_their_service_when_they_changed()
    {
        var now = new DateTime(2026, 12, 3, 9, 0, 0);
        var daily = new BackupJob
        {
            Id = Guid.NewGuid(),
            Name = "Docs",
            RepositoryId = _repository.Id,
            Schedules = [new BackupSchedule { Kind = ScheduleKind.Daily, Time = new TimeOnly(20, 0) }],
            OverdueDays = 3,
        };
        var byHand = new BackupJob { Id = Guid.NewGuid(), Name = "Photos", RepositoryId = _repository.Id };
        var local = new BackupJob { Id = Guid.NewGuid(), Name = "Local", RepositoryId = _test.Store.Load().Repositories.Single(r => r.Name == "Local").Id };

        Assert.False(_reports.NotifiesCentrally(_repository.Id));
        Assert.Equal(2, await _reports.SyncJobsAsync([daily, byHand, local], now));
        var (repository, jobs) = _provider.JobLists.Single(list => list.Repository == _repository.Id);
        Assert.Equal(
            [
                new RunReportJob(daily.Id.ToString(), "Docs", new DateTimeOffset(now.Date.AddHours(20)), 3),
                new RunReportJob(byHand.Id.ToString(), "Photos", null, 0),
            ],
            jobs.OrderBy(job => job.Name));
        // The other repository of the service learns that it has none.
        Assert.Empty(_provider.JobLists.Single(list => list.Repository == _other.Id).Jobs);

        // Unchanged: nothing goes.
        Assert.Equal(0, await _reports.SyncJobsAsync([daily, byHand, local], now.AddMinutes(30)));

        // The next time moved on: it goes again – once the service can be reached.
        _provider.Unavailable.Add(_repository.Id);
        Assert.Equal(0, await _reports.SyncJobsAsync([daily, byHand, local], now.AddHours(12)));
        _provider.Unavailable.Clear();
        Assert.Equal(1, await _reports.SyncJobsAsync([daily, byHand, local], now.AddHours(12)));
        Assert.Equal(new DateTimeOffset(now.Date.AddDays(1).AddHours(20)), _provider.JobLists[^1].Jobs.Single(job => job.Name == "Docs").NextRunAt);

        // Refused: not tried again until the jobs change.
        _provider.Rejected.Add(_repository.Id);
        Assert.Equal(0, await _reports.SyncJobsAsync([daily], now.AddHours(12)));
        _provider.Rejected.Clear();
        Assert.Equal(0, await _reports.SyncJobsAsync([daily], now.AddHours(12)));
        Assert.Equal(3, _provider.JobLists.Count);
    }

    [Fact]
    public void Runs_become_reports()
    {
        var started = new DateTimeOffset(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);
        Assert.Null(RunReports.FromBackup(new BackupRunSummary { Started = started, Duration = TimeSpan.Zero, Outcome = BackupOutcome.Skipped }, null));
        var failed = RunReports.FromBackup(new BackupRunSummary
        {
            Started = started, Duration = TimeSpan.FromMinutes(1), Outcome = BackupOutcome.Failed, Message = "No space left",
        }, null)!;
        Assert.Equal((RunReportKind.Backup, RunReportOutcome.Failed, "No space left"), (failed.Kind, failed.Outcome, failed.Message));

        Assert.Equal(RunReportOutcome.Failed, RunReports.FromCheck(new CheckRecord(started, TimeSpan.Zero, CheckDepth.Normal, CheckOutcome.ProblemsFound)
        {
            Messages = ["segment 12 damaged"],
        }).Outcome);
        Assert.Equal(RunReportOutcome.Warnings, RunReports.FromCheck(new CheckRecord(started, TimeSpan.Zero, CheckDepth.Repair, CheckOutcome.Repaired)).Outcome);
        Assert.Equal(RunReportOutcome.Cancelled, RunReports.Cleanup(RunReportKind.Compact, started, TimeSpan.Zero, cancelled: true, null).Outcome);
    }

    private sealed class ReportingPlugin(ReportingProvider provider) : IBorgStudioPlugin
    {
        public void Register(IPluginRegistrar registrar) => registrar.AddRepositoryProvider(provider);
    }

    /// <summary>A provider whose service takes reports; some repositories unreachable or refused.</summary>
    private sealed class ReportingProvider : IRepositoryProvider, IRunReportReceiver
    {
        public HashSet<Guid> Unavailable { get; } = [];

        public HashSet<Guid> Rejected { get; } = [];

        public List<(Guid Repository, RunReportKind Kind)> Received { get; } = [];

        public List<RunReport> Reports { get; } = [];

        public string Id => "reporting";

        public string DisplayName => "Reporting";

        public string Description => "";

        public IReadOnlyList<ProviderField> Fields => [new("path", "Path", ProviderFieldKind.FolderPath)];

        public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> values) => [];

        public RepositoryLocation GetLocation(IReadOnlyDictionary<string, string> values) => new(values["path"]);

        public Task SendReportAsync(RunReportRequest request, CancellationToken cancellationToken)
        {
            var repository = Guid.Parse(request.Values["id"]);
            if (Unavailable.Contains(repository))
                throw new RepositoryUnavailableException("down");
            if (Rejected.Contains(repository))
                throw new RunReportRejectedException("gone");
            Received.Add((repository, request.Report.Kind));
            Reports.Add(request.Report);
            return Task.CompletedTask;
        }

        public List<(Guid Repository, IReadOnlyList<RunReportJob> Jobs)> JobLists { get; } = [];

        public Task SendJobsAsync(RunJobsRequest request, CancellationToken cancellationToken)
        {
            var repository = Guid.Parse(request.Values["id"]);
            if (Unavailable.Contains(repository))
                throw new RepositoryUnavailableException("down");
            if (Rejected.Contains(repository))
                throw new RunReportRejectedException("gone");
            JobLists.Add((repository, request.Jobs));
            return Task.CompletedTask;
        }
    }
}
