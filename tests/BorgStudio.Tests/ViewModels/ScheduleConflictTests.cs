using System.Text.Json.Nodes;
using BorgStudio.App.Resources;
using BorgStudio.App.Services;
using BorgStudio.App.ViewModels;
using BorgStudio.Core.Backups;
using BorgStudio.Core.Checks;
using BorgStudio.Core.Notifications;
using BorgStudio.Core.Repositories;
using BorgStudio.Core.Settings;
using BorgStudio.Tests.TestSupport;

namespace BorgStudio.Tests.ViewModels;

/// <summary>
/// Schedules of one repository that start together: the hint in the editors, the warning in the overview after several
/// runs turned away, and the line in the notification.
/// </summary>
public sealed class ScheduleConflictTests : IDisposable
{
    private readonly TestServices _test = new();
    private readonly RepositoryConfig _repository;

    private static readonly BackupSchedule Every15 = new() { Kind = ScheduleKind.EveryMinutes, Minutes = 15 };
    private static readonly BackupSchedule Every5 = new() { Kind = ScheduleKind.EveryMinutes, Minutes = 5 };

    public ScheduleConflictTests()
    {
        _repository = new RepositoryConfig
        {
            Id = Guid.NewGuid(),
            Name = "Disk",
            ProviderId = "local",
            ProviderValues = new Dictionary<string, string> { ["path"] = _test.Directory.Combine("repo") },
            PassphraseMode = PassphraseMode.None,
            EncryptionMode = "none",
            Check = new CheckPolicy { Schedules = [Every5] },
        };
        Directory.CreateDirectory(_test.Directory.Combine("repo"));
        Directory.CreateDirectory(_test.Directory.Combine("Documents"));
    }

    public void Dispose() => _test.Dispose();

    private BackupJob Job(string name, params BackupSchedule[] schedules) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        RepositoryId = _repository.Id,
        Sources = [_test.Directory.Combine("Documents")],
        Exclusions = new BackupExclusions { CachesAndTemp = false },
        Schedules = [.. schedules],
    };

    [Fact]
    public void Schedules_starting_at_the_same_minute_are_found()
    {
        var from = new DateTime(2026, 11, 28, 22, 3, 0);
        Assert.Equal(new DateTime(2026, 11, 28, 22, 15, 0), ScheduleConflicts.FirstShared([Every15], [Every5], from));

        // Daily at 20:00 and every four hours from midnight meet at 20:00; 20:30 never does.
        var daily = new BackupSchedule { Kind = ScheduleKind.Daily, Time = new TimeOnly(20, 0) };
        var fourHours = new BackupSchedule { Kind = ScheduleKind.EveryHours, Hours = 4, Time = new TimeOnly(0, 0) };
        Assert.Equal(new DateTime(2026, 11, 28, 20, 0, 0), ScheduleConflicts.FirstShared([daily], [fourHours], from.Date));
        Assert.Null(ScheduleConflicts.FirstShared([daily with { Time = new TimeOnly(20, 30) }], [fourHours], from));

        // Monthly on the first Sunday at 03:00 against weekdays at 03:00: only when the Sunday is ticked.
        var monthly = new BackupSchedule { Kind = ScheduleKind.MonthlyWeekday, Week = 1, Weekday = DayOfWeek.Sunday, Time = new TimeOnly(3, 0) };
        var workdays = new BackupSchedule { Kind = ScheduleKind.Weekdays, Days = [DayOfWeek.Monday, DayOfWeek.Friday], Time = new TimeOnly(3, 0) };
        Assert.Null(ScheduleConflicts.FirstShared([monthly], [workdays], from));
        Assert.Equal(new DateTime(2026, 12, 6, 3, 0, 0), ScheduleConflicts.FirstShared([monthly], [workdays with { Days = [DayOfWeek.Sunday] }], from));

        // The repository's other jobs and its checks; not the job itself, not other repositories.
        var job = Job("Documents", Every15);
        var other = Job("Photos", new BackupSchedule { Kind = ScheduleKind.EveryHours, Hours = 1, Time = new TimeOnly(0, 0) });
        var elsewhere = Job("Elsewhere", Every15) with { RepositoryId = Guid.NewGuid() };
        var conflicts = ScheduleConflicts.Find(job.Schedules, _repository.Id, job.Id, [job, other, elsewhere], _repository.Check, from);
        Assert.Equal(["Photos", null], conflicts.Select(conflict => conflict.JobName));
        Assert.True(conflicts[1].IsCheck);
    }

    [Fact]
    public void The_editors_point_out_schedules_that_start_together()
    {
        var other = Job("Photos", new BackupSchedule { Kind = ScheduleKind.Daily, Time = new TimeOnly(12, 0) });
        var editor = new BackupJobEditorViewModel(_repository, FakeBorg.Installation, _test.Dialogs, jobs: [other]);
        Assert.False(editor.HasScheduleConflict);

        editor.AddScheduleCommand.Execute(null);
        var schedule = editor.Schedules.Single();
        schedule.SelectedKind = schedule.KindOptions.Single(option => option.Value == ScheduleKind.EveryMinutes);
        Assert.True(editor.HasScheduleConflict);
        Assert.Contains(Strings.ScheduleConflictCheck, editor.ScheduleConflictText);
        Assert.Contains(BorgTexts.Format(Strings.ScheduleConflictJob, "Photos"), editor.ScheduleConflictText);

        // Every 15 minutes against checks every 5 minutes still meets; 20:07 daily meets nothing.
        schedule.SelectedKind = schedule.KindOptions.Single(option => option.Value == ScheduleKind.Daily);
        schedule.Time = new TimeSpan(20, 7, 0);
        Assert.False(editor.HasScheduleConflict);

        // The repository editor: its check schedules against the repository's jobs.
        _test.Store.Save([_repository]);
        _test.Jobs.Save([Job("Documents", Every15)]);
        var repositoryEditor = new RepositoryEditorViewModel(_test.Services, FakeBorg.Installation, _repository);
        Assert.True(repositoryEditor.HasCheckConflict);
        Assert.Contains(BorgTexts.Format(Strings.ScheduleConflictJob, "Documents"), repositoryEditor.CheckConflictText);
        var check = repositoryEditor.CheckSchedules.Single();
        check.SelectedKind = check.KindOptions.Single(option => option.Value == ScheduleKind.Daily);
        check.Time = new TimeSpan(3, 7, 0);
        Assert.False(repositoryEditor.HasCheckConflict);
    }

    [Fact]
    public void Several_runs_in_a_row_turned_away_are_told_in_the_overview()
    {
        var job = Job("Documents", Every15);
        var now = new DateTime(2026, 11, 29, 0, 40, 0);
        BackupRunSummary Busy(int minute) => new()
        {
            Started = new DateTimeOffset(now.AddMinutes(-minute)),
            Duration = TimeSpan.Zero,
            Outcome = BackupOutcome.Failed,
            SkipReason = BackupSkipReason.RepositoryBusy,
        };
        var succeeded = new BackupRunSummary { Started = new DateTimeOffset(now.AddMinutes(-70)), Duration = TimeSpan.FromMinutes(1), Outcome = BackupOutcome.Succeeded };

        Assert.Equal(HealthReason.LastRunFailed, JobHealth.Evaluate(job, [Busy(10), succeeded], now).Reason);
        var health = JobHealth.Evaluate(job, [Busy(10), Busy(25), succeeded], now);
        Assert.Equal(HealthReason.RepositoryBusy, health.Reason);
        Assert.True(health.Level >= HealthLevel.Warning);
        Assert.Equal(2, JobHealth.BusyRuns(job, [Busy(10), Busy(25), succeeded]));
    }

    [Fact]
    public async Task The_notification_tells_what_starts_at_the_same_time()
    {
        var job = Job("Documents", Every15) with { Notify = true };
        _test.Store.Save([_repository]);
        _test.Jobs.Save([job]);
        _test.Settings.Save(new AppSettings
        {
            Notifications = new NotificationSettings
            {
                Webhook = new WebhookChannel { Enabled = true, Events = [NotificationEvent.Failed], Url = "https://example.com/hook" },
            },
        });
        var runner = new ScheduledJobRunner(_test.Services, MainViewModel.CreateScheduledAccess(_test.Services));

        using (RepositoryLock.TryAcquire(runner.Runner.LockDirectory, _repository.Id))
            await runner.RunAsync(job.Id);

        var message = (string?)JsonNode.Parse(Assert.Single(_test.Http.Requests).Body)!["message"];
        Assert.Contains(Strings.ScheduleConflictCheck, message);
    }
}
