namespace BorgStudio.Core.Backups;

/// <summary>How a job's archives are named, and which archives belong to a job.</summary>
public static class BackupNames
{
    /// <summary>"Dokumente &amp; Fotos" → "Dokumente-Fotos": safe in an archive name and for later per-job clean-ups.</summary>
    public static string ArchivePrefix(string jobName)
    {
        var safe = new string(jobName.Trim().Select(c => char.IsLetterOrDigit(c) || c is '_' or '.' ? c : '-').ToArray());
        while (safe.Contains("--", StringComparison.Ordinal))
            safe = safe.Replace("--", "-", StringComparison.Ordinal);
        safe = safe.Trim('-');
        return safe.Length > 0 ? safe : "backup";
    }

    /// <summary>The new archive's name; borg fills in the computer's name and the time.</summary>
    public static string ArchiveName(string jobName) => $"{ArchivePrefix(jobName)}-{{hostname}}-{{now:%Y-%m-%dT%H:%M:%S}}";

    /// <summary>
    /// The archives this computer created for the job – "Documents-{hostname}-*" – which is what its clean-up looks at.
    /// With the host name a job "Documents-Old" (or another computer backing up into the same repository) stays out.
    /// </summary>
    public static string ArchiveGlob(string jobName) => $"{ArchivePrefix(jobName)}-{{hostname}}-*";

    /// <summary>
    /// What <see cref="ArchiveGlob"/> means for a server that cleans up: "Documents-laptop-" from an archive the job created
    /// ("Documents-laptop-2026-12-02T10:00:00") – borg filled in the host name, so it is the one borg uses here.
    /// <c>null</c> if the name is not one of the job's.
    /// </summary>
    public static string? RulePrefix(string jobName, string archiveName)
    {
        var prefix = ArchivePrefix(jobName) + "-";
        const int TimeLength = 19; // 2026-12-02T10:00:00
        if (!archiveName.StartsWith(prefix, StringComparison.Ordinal) || archiveName.Length < prefix.Length + 2 + TimeLength)
            return null;
        var time = archiveName[^TimeLength..];
        if (!DateTime.TryParseExact(time, "yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _) || archiveName[^(TimeLength + 1)] != '-')
            return null;
        return archiveName[..^TimeLength];
    }

    /// <summary>
    /// What an archive kept for good starts with: it no longer fits <see cref="ArchiveGlob"/>, so its job's clean-up leaves it
    /// alone (on every computer – the name is in the repository).
    /// </summary>
    public const string KeepPrefix = "keep-";

    public static bool IsKept(string archiveName) => archiveName.StartsWith(KeepPrefix, StringComparison.Ordinal);

    /// <summary>"Docs-pc-2026-11-20" → "keep-Docs-pc-2026-11-20".</summary>
    public static string Kept(string archiveName) => IsKept(archiveName) ? archiveName : KeepPrefix + archiveName;

    /// <summary>"keep-Docs-pc-2026-11-20" → "Docs-pc-2026-11-20".</summary>
    public static string Unkept(string archiveName) => IsKept(archiveName) ? archiveName[KeepPrefix.Length..] : archiveName;
}
