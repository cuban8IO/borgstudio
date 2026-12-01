using System.Globalization;
using BorgStudio.App.Controls;
using BorgStudio.App.Resources;
using BorgStudio.Core.Backups;
using BorgStudio.Core.Storage;
using CommunityToolkit.Mvvm.Input;

namespace BorgStudio.App.ViewModels;

/// <summary>A repository with its jobs and their runs (newest first), for the overview.</summary>
/// <param name="RestoreTests">Each job's last restore test, if it had one.</param>
public sealed record DashboardRepository(RepositoryItemViewModel Item, IReadOnlyList<(BackupJob Job, IReadOnlyList<BackupRunSummary> Runs)> Jobs,
    IReadOnlyDictionary<Guid, Core.Checks.RestoreTestRecord>? RestoreTests = null);

/// <summary>
/// "Alle Repositories": what all repositories take up and save, how reliable the backups are, which storage fills up
/// first – and each repository with its state, problems first. Clicking a repository opens it.
/// </summary>
public sealed class DashboardViewModel
{
    private readonly IReadOnlyList<DashboardRepository> _repositories;
    private readonly DateTimeOffset _now;

    public DashboardViewModel(IReadOnlyList<DashboardRepository> repositories, DateTimeOffset now, Action<RepositoryItemViewModel> open)
    {
        _repositories = repositories;
        _now = now;
        Rows = [.. repositories.Select(repository => new DashboardRowViewModel(repository, now, open))
            .OrderByDescending(row => row.Level)
            .ThenBy(row => row.Item.Forecast?.FullAt ?? DateTimeOffset.MaxValue)
            .ThenBy(row => row.Item.Storage?.FreeFraction ?? 1)];
        Days = RepositoryStatisticsViewModel.Calendar(repositories.SelectMany(repository => repository.Jobs), now);
    }

    /// <summary>The repositories, problems first, then the one that fills up first.</summary>
    public IReadOnlyList<DashboardRowViewModel> Rows { get; }

    public IReadOnlyList<CalendarDay> Days { get; }

    private IEnumerable<StorageUsage> Usages => _repositories.Select(repository => repository.Item.Storage).OfType<StorageUsage>();

    // --- Key figures ---

    /// <summary>"1,42 TB" – what all repositories take up.</summary>
    public string StoredText => BorgTexts.Size(Usages.Sum(usage => usage.RepositoryBytes ?? 0));

    /// <summary>"3 Repositories".</summary>
    public string RepositoriesText => BorgTexts.Format(Strings.DashRepositories, _repositories.Count);

    /// <summary>"94 %" – what deduplication and compression save over all repositories borg reported on.</summary>
    public string SavingsText => Stats is { Count: > 0 } stats && stats.Sum(stat => (double)stat.TotalSize) is > 0 and var total
        ? $"{Math.Round(100 * (1 - stats.Sum(stat => (double)stat.UniqueCompressedSize) / total))} %"
        : "–";

    /// <summary>"23,8 TB → 1,42 TB".</summary>
    public string SavingsDetailText => Stats is { Count: > 0 } stats
        ? $"{BorgTexts.Size(stats.Sum(stat => stat.TotalSize))} → {BorgTexts.Size(stats.Sum(stat => stat.UniqueCompressedSize))}"
        : Strings.DashNoStats;

    private List<RepositoryStats> Stats => [.. Usages.Select(usage => usage.Repository).OfType<RepositoryStats>()];

    private List<BackupRunSummary> RecentRuns =>
    [
        .. _repositories.SelectMany(repository => repository.Jobs).SelectMany(entry => entry.Runs)
            .Where(run => run.Outcome != BackupOutcome.Cancelled && _now - run.Started <= TimeSpan.FromDays(30)),
    ];

    /// <summary>"97 %" of the backups of the last 30 days worked.</summary>
    public string SuccessRateText => RecentRuns is { Count: > 0 } runs
        ? $"{Math.Round(100.0 * runs.Count(Worked) / runs.Count)} %"
        : "–";

    public string SuccessDetailText => BorgTexts.Format(Strings.StatsSuccessDetail, RecentRuns.Count(Worked), RecentRuns.Count);

    private DashboardRowViewModel? FillsFirst =>
        Rows.Where(row => row.Item.Forecast?.FullAt is not null).MinBy(row => row.Item.Forecast!.FullAt);

    /// <summary>"~4 Mon." until the first storage is full; "–" if none is foreseeable.</summary>
    public string EarliestFullText => FillsFirst?.Item.Forecast?.FullAt is { } at ? Until(at - _now) : "–";

    /// <summary>"NAS, Ende April 2027" / "nicht absehbar".</summary>
    public string EarliestFullDetailText => FillsFirst is { Item.Forecast.FullAt: { } at } row
        ? $"{row.Item.Name}, {at.ToLocalTime().ToString("MMMM yyyy", CultureInfo.CurrentCulture)}"
        : Strings.DashNotForeseeable;

    /// <summary>The first storage is full within 90 days.</summary>
    public bool IsFullSoon => FillsFirst?.Item.Forecast?.FullAt is { } at && at - _now < TimeSpan.FromDays(90);

    /// <summary>"~5 Tage", "~3 Wo.", "~4 Mon.", "~2 J.".</summary>
    internal static string Until(TimeSpan time) => time.TotalDays switch
    {
        < 1 => Strings.DashToday,
        < 14 => BorgTexts.Format(Strings.DashDays, Math.Round(time.TotalDays)),
        < 60 => BorgTexts.Format(Strings.DashWeeks, Math.Round(time.TotalDays / 7)),
        < 730 => BorgTexts.Format(Strings.DashMonths, Math.Round(time.TotalDays / 30.44)),
        _ => BorgTexts.Format(Strings.DashYears, Math.Round(time.TotalDays / 365.25)),
    };

    private static bool Worked(BackupRunSummary run) => run.Outcome is BackupOutcome.Succeeded or BackupOutcome.Warnings;
}

/// <summary>One line of a repository's state: what ("Prüfung"), how it is ("vor 3 Tagen ok"), and its level for the dot.</summary>
public sealed record DashboardStatus(string Label, string Text, HealthLevel Level)
{
    public bool IsCritical => Level == HealthLevel.Critical;

    public bool IsWarning => Level == HealthLevel.Warning;

    public bool IsOk => Level == HealthLevel.Ok;

    public bool IsInfo => Level == HealthLevel.Info;
}

/// <summary>A repository in the overview: its storage bar, its state (the worst of its jobs and its storage), its last backup.</summary>
public sealed partial class DashboardRowViewModel
{
    private readonly Action<RepositoryItemViewModel> _open;

    public DashboardRowViewModel(DashboardRepository repository, DateTimeOffset now, Action<RepositoryItemViewModel> open)
    {
        _open = open;
        Item = repository.Item;
        var local = now.LocalDateTime;
        var health = repository.Jobs.Select(entry => (entry.Job, Health: JobHealth.Evaluate(entry.Job, entry.Runs, local))).ToList();

        // Each problem with its level; the worst one is told, the others counted.
        var problems = new List<(HealthLevel Level, string Text)>();
        switch (Item.CheckHealth)
        {
            case (_, Core.Checks.CheckHealthReason.Damaged):
                problems.Add((HealthLevel.Critical, Strings.DashCheckProblems));
                break;
            case (_, Core.Checks.CheckHealthReason.NotRun):
                problems.Add((HealthLevel.Warning, Strings.DashCheckNotRun));
                break;
            case (_, Core.Checks.CheckHealthReason.Overdue):
                problems.Add((HealthLevel.Warning, Strings.DashCheckOverdue));
                break;
            // Backed up, but its integrity never checked.
            case (_, Core.Checks.CheckHealthReason.Fine) when Item.LastVerdict is null && repository.Jobs.Any(entry => entry.Runs.Any(run => run.Outcome is BackupOutcome.Succeeded or BackupOutcome.Warnings)):
                problems.Add((HealthLevel.Warning, Strings.DashCheckNever));
                break;
        }
        if (Item.StorageLevel == StorageLevel.Full)
            problems.Add((HealthLevel.Critical, Strings.DashStorageFull));
        else if (Item.StorageLevel == StorageLevel.Low)
            problems.Add((HealthLevel.Warning, Strings.DashStorageLow));
        foreach (var (job, _) in repository.Jobs)
        {
            switch (repository.RestoreTests?.GetValueOrDefault(job.Id))
            {
                case { Outcome: Core.Checks.RestoreTestOutcome.Failed }:
                    problems.Add((HealthLevel.Critical, BorgTexts.Format(Strings.DashRestoreTestFailed, job.Name)));
                    break;
                case { Outcome: Core.Checks.RestoreTestOutcome.NotRun, Automatic: true }:
                    problems.Add((HealthLevel.Warning, BorgTexts.Format(Strings.DashRestoreTestNotRun, job.Name)));
                    break;
            }
        }
        foreach (var (job, state) in health.Where(entry => entry.Health.Level is HealthLevel.Warning or HealthLevel.Critical))
            problems.Add((state.Level, BorgTexts.Format(Reason(state, now), job.Name, state.LastSuccess is { } at ? (int)(now - at).TotalDays : 0)));

        if (problems.Count > 0)
        {
            var worst = problems.OrderByDescending(problem => problem.Level).First();
            Level = worst.Level;
            HealthText = problems.Count > 1 ? BorgTexts.Format(Strings.DashMoreProblems, worst.Text, problems.Count - 1) : worst.Text;
        }
        else
        {
            Level = health.Any(entry => entry.Health.Level == HealthLevel.Ok) ? HealthLevel.Ok : HealthLevel.Info;
            HealthText = repository.Jobs.Count == 0 ? Strings.DashNoJobs
                : Level == HealthLevel.Ok ? Strings.DashAllWell
                : Strings.DashByHandOnly;
        }

        Statuses = [BackupStatus(repository, health, now), CheckStatus(now), RestoreStatus(repository)];

        var lastSuccess = health.Select(entry => entry.Health.LastSuccess).Max();
        LastBackupText = (lastSuccess is { } last
            ? BorgTexts.Format(Strings.DashLastBackup, Ago(now - last))
            : Strings.DashNeverBackedUp)
            + " · " + (Item.LastVerdict is { } check ? BorgTexts.Format(Strings.DashChecked, Ago(now - check.Started)) : Strings.DashNeverChecked);
    }

    public RepositoryItemViewModel Item { get; }

    public HealthLevel Level { get; }

    /// <summary>Always shown: backups, integrity check, restore test – each with its own state.</summary>
    public IReadOnlyList<DashboardStatus> Statuses { get; }

    private static DashboardStatus BackupStatus(DashboardRepository repository, IReadOnlyList<(BackupJob Job, JobHealth Health)> health,
        DateTimeOffset now)
    {
        if (repository.Jobs.Count == 0)
            return new(Strings.DashStatusBackups, Strings.DashNoJobs, HealthLevel.Info);
        var worst = health.MaxBy(entry => entry.Health.Level);
        if (worst.Health.Level is HealthLevel.Warning or HealthLevel.Critical)
            return new(Strings.DashStatusBackups, BorgTexts.Format(Reason(worst.Health, now), worst.Job.Name,
                worst.Health.LastSuccess is { } at ? (int)(now - at).TotalDays : 0), worst.Health.Level);
        return health.Max(entry => entry.Health.LastSuccess) is { } last
            ? new(Strings.DashStatusBackups, BorgTexts.Format(Strings.DashStatusLast, Ago(now - last)), HealthLevel.Ok)
            : new(Strings.DashStatusBackups, Strings.DashNeverBackedUp, HealthLevel.Info);
    }

    private DashboardStatus CheckStatus(DateTimeOffset now)
    {
        var verdict = Item.LastVerdict;
        return Item.CheckHealth.Reason switch
        {
            Core.Checks.CheckHealthReason.Damaged => new(Strings.DashStatusCheck, Strings.DashCheckProblems, HealthLevel.Critical),
            Core.Checks.CheckHealthReason.NotRun => new(Strings.DashStatusCheck, Strings.DashCheckNotRun, HealthLevel.Warning),
            Core.Checks.CheckHealthReason.Overdue => new(Strings.DashStatusCheck, Strings.DashCheckOverdue, HealthLevel.Warning),
            _ when verdict is null => new(Strings.DashStatusCheck, Strings.DashNeverChecked, HealthLevel.Warning),
            _ => new(Strings.DashStatusCheck, BorgTexts.Format(verdict.Depth == Core.Checks.CheckDepth.Full ? Strings.DashStatusCheckedFull : Strings.DashStatusChecked,
                Ago(now - verdict.Started)), HealthLevel.Ok),
        };
    }

    private static DashboardStatus RestoreStatus(DashboardRepository repository)
    {
        var tests = repository.Jobs.Select(entry => (entry.Job, Test: repository.RestoreTests?.GetValueOrDefault(entry.Job.Id))).ToList();
        if (tests.FirstOrDefault(entry => entry.Test?.Outcome == Core.Checks.RestoreTestOutcome.Failed) is { Test: not null } failed)
            return new(Strings.DashStatusRestore, BorgTexts.Format(Strings.DashStatusRestoreFailed, failed.Job.Name), HealthLevel.Critical);
        if (tests.FirstOrDefault(entry => entry.Test is { Outcome: Core.Checks.RestoreTestOutcome.NotRun, Automatic: true }) is { Test: not null } notRun)
            return new(Strings.DashStatusRestore, BorgTexts.Format(Strings.DashStatusRestoreNotRun, notRun.Job.Name), HealthLevel.Warning);
        if (tests.Any(entry => entry.Test?.Outcome == Core.Checks.RestoreTestOutcome.Ok))
            return new(Strings.DashStatusRestore, Strings.DashStatusRestoreOk, HealthLevel.Ok);
        return new(Strings.DashStatusRestore, Strings.DashStatusRestoreNone, HealthLevel.Info);
    }

    public string HealthText { get; }

    public string LastBackupText { get; }

    /// <summary>"ok", "warn", "fail" or "" (no judgement): the color of the state dot.</summary>
    public string LevelKind => Level switch
    {
        HealthLevel.Critical => "fail",
        HealthLevel.Warning => "warn",
        HealthLevel.Ok => "ok",
        _ => "",
    };

    public bool IsCritical => Level == HealthLevel.Critical;

    public bool IsWarning => Level == HealthLevel.Warning;

    public bool IsOk => Level == HealthLevel.Ok;

    public bool IsInfo => Level == HealthLevel.Info;

    /// <summary>"Frei 240 GB von 1000 GB (24 %)", or the repository's size alone.</summary>
    public string StorageText => Item.HasStorageBar ? Item.StorageFreeText : Item.StorageText;

    /// <summary>"voll ~Ende Apr. 2027"; empty if not foreseeable.</summary>
    public string FullText => Item.Forecast?.FullAt is { } at
        ? BorgTexts.Format(Strings.DashFullBy, at.ToLocalTime().ToString("MMM yyyy", CultureInfo.CurrentCulture))
        : "";

    public bool HasFullText => FullText.Length > 0;

    [RelayCommand]
    private void Open() => _open(Item);

    private static string Reason(JobHealth health, DateTimeOffset now) => health.Reason switch
    {
        HealthReason.NeverBackedUp => Strings.DashReasonNever,
        HealthReason.LastRunFailed => Strings.DashReasonFailed,
        HealthReason.Missed => Strings.DashReasonMissed,
        HealthReason.MissedTwice => Strings.DashReasonMissedTwice,
        HealthReason.Overdue => Strings.DashReasonOverdue,
        HealthReason.RepositoryBusy => Strings.DashReasonBusy,
        _ => "{0}",
    };

    private static string Ago(TimeSpan age) => age.TotalHours < 1 ? BorgTexts.Format(Strings.StatsAgoMinutes, Math.Max(1, (int)age.TotalMinutes))
        : age.TotalDays < 1 ? BorgTexts.Format(Strings.StatsAgoHours, (int)age.TotalHours)
        : BorgTexts.Format(Strings.StatsAgoDays, (int)age.TotalDays);
}
