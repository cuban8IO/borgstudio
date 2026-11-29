using BorgStudio.Core.Checks;

namespace BorgStudio.Core.Backups;

/// <summary>Another scheduled run of the same repository that starts at the same time.</summary>
/// <param name="JobName">The other job; <c>null</c> for the repository's check.</param>
/// <param name="At">The first time both start (local time).</param>
public sealed record ScheduleConflict(string? JobName, DateTime At)
{
    public bool IsCheck => JobName is null;
}

/// <summary>
/// Schedules of one repository that start at the same minute. Only one run may work on a repository at a time: a
/// scheduled backup that finds it busy fails (a scheduled check waits for it).
/// </summary>
public static class ScheduleConflicts
{
    /// <summary>How far ahead to compare: every schedule runs at least once in two months.</summary>
    private const int SearchDays = 62;

    /// <summary>The first time after <paramref name="from"/> both sets of schedules start a run; <c>null</c> if never (within two months).</summary>
    public static DateTime? FirstShared(IEnumerable<BackupSchedule> first, IEnumerable<BackupSchedule> second, DateTime from)
    {
        var a = first.Where(schedule => schedule.IsValid).ToList();
        var b = second.Where(schedule => schedule.IsValid).ToList();
        if (a.Count == 0 || b.Count == 0)
            return null;
        for (var day = from.Date; day <= from.Date.AddDays(SearchDays); day = day.AddDays(1))
        {
            var starts = Starts(a, day);
            if (starts.Count == 0)
                continue;
            var shared = Starts(b, day).Where(starts.Contains).Select(time => day + time.ToTimeSpan()).Where(at => at > from).Order().ToList();
            if (shared.Count > 0)
                return shared[0];
        }
        return null;
    }

    /// <summary>
    /// What starts together with <paramref name="schedules"/> on the repository: its other jobs (not
    /// <paramref name="exceptJob"/>) and its check schedules.
    /// </summary>
    public static IReadOnlyList<ScheduleConflict> Find(IEnumerable<BackupSchedule> schedules, Guid repositoryId, Guid? exceptJob,
        IEnumerable<BackupJob> jobs, CheckPolicy? checks, DateTime now)
    {
        var mine = schedules.ToList();
        var conflicts = new List<ScheduleConflict>();
        foreach (var job in jobs.Where(job => job.RepositoryId == repositoryId && job.Id != exceptJob))
            if (FirstShared(mine, job.Schedules, now) is { } at)
                conflicts.Add(new ScheduleConflict(job.Name, at));
        if (checks is not null && FirstShared(mine, checks.Schedules, now) is { } check)
            conflicts.Add(new ScheduleConflict(null, check));
        return conflicts;
    }

    private static HashSet<TimeOnly> Starts(IEnumerable<BackupSchedule> schedules, DateTime day) =>
        [.. schedules.Where(schedule => schedule.RunsOn(day)).SelectMany(schedule => schedule.TimesOfDay())];
}
