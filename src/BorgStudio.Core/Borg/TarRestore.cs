using System.Formats.Tar;

namespace BorgStudio.Core.Borg;

/// <summary>
/// Restores from a tar stream whose items carry their full paths in the archive (as a BorgStudio Server sends them):
/// writes them as <c>borg extract</c> would for a <see cref="RestoreRun"/> – leading segments dropped, into the run's
/// folder, existing files overwritten, times (and on Linux/macOS permissions) as in the archive. What cannot be written
/// here (a name Windows does not allow, a link it may not create) becomes a warning, like borg's.
/// </summary>
public static class TarRestore
{
    /// <summary>How often a large file reports progress while it is written.</summary>
    private const int ReportEvery = 4 << 20;

    /// <param name="total">About how many bytes come (for the progress bar).</param>
    public static async Task<BorgResult<BorgExtractResult>> ExtractAsync(Stream tar, RestoreRun run, long total,
        IProgress<BorgExtractProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        var links = new List<string>();
        var folders = new List<(string Path, DateTimeOffset Modified)>();
        long done = 0;
        progress?.Report(new BorgExtractProgress(0, total, null, Preparing: true));
        try
        {
            await using var reader = new TarReader(tar);
            while (await reader.GetNextEntryAsync(copyData: false, cancellationToken) is { } entry)
            {
                var name = entry.Name.Trim('/');
                if (name.Length == 0)
                    continue;
                if (Destination(run, name) is not { } destination)
                {
                    if (!IsParentOfRun(run, name))
                        warnings.Add($"{name}: {Messages.PathNotAllowed}");
                    continue;
                }
                if (links.Any(link => destination.StartsWith(link + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                {
                    warnings.Add($"{name}: {Messages.BelowLink}");
                    continue;
                }

                try
                {
                    switch (entry.EntryType)
                    {
                        case TarEntryType.Directory:
                            Directory.CreateDirectory(destination);
                            folders.Add((destination, entry.ModificationTime));
                            break;

                        case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                            done = await WriteFileAsync(entry, destination, name, done, total, progress, cancellationToken);
                            written[name] = destination;
                            break;

                        case TarEntryType.HardLink:
                            if (!written.TryGetValue(entry.LinkName.Trim('/'), out var original))
                            {
                                warnings.Add($"{name}: {Messages.LinkTargetMissing}");
                                break;
                            }
                            Prepare(destination);
                            File.Copy(original, destination, overwrite: true);
                            written[name] = destination;
                            break;

                        case TarEntryType.SymbolicLink:
                            Prepare(destination);
                            File.CreateSymbolicLink(destination, entry.LinkName);
                            links.Add(destination);
                            break;

                        default:
                            warnings.Add($"{name}: {Messages.KindNotRestored}");
                            break;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                                      or NotSupportedException && exception is not EndOfStreamException)
                {
                    if (exception.InnerException is HttpRequestException)
                        throw;
                    warnings.Add($"{name}: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return BorgResult<BorgExtractResult>.Failure(new BorgError(BorgErrorKind.Cancelled));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException)
        {
            // The stream broke or ended early: what came is written, the rest is missing.
            return BorgResult<BorgExtractResult>.Failure(new BorgError(BorgErrorKind.ConnectionFailed, exception.Message));
        }

        // Folders last (writing into them changed their times), innermost first.
        for (var index = folders.Count - 1; index >= 0; index--)
        {
            try
            {
                Directory.SetLastWriteTimeUtc(folders[index].Path, folders[index].Modified.UtcDateTime);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        progress?.Report(new BorgExtractProgress(done, Math.Max(total, done), null));
        return BorgResult<BorgExtractResult>.Success(new BorgExtractResult(warnings));
    }

    private static async Task<long> WriteFileAsync(TarEntry entry, string destination, string name, long done, long total,
        IProgress<BorgExtractProgress>? progress, CancellationToken cancellationToken)
    {
        Prepare(destination);
        progress?.Report(new BorgExtractProgress(done, Math.Max(total, done), name));
        await using (var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
        {
            if (entry.DataStream is { } data)
            {
                var buffer = new byte[1 << 16];
                long sinceReport = 0;
                int read;
                while ((read = await data.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    done += read;
                    sinceReport += read;
                    if (sinceReport >= ReportEvery)
                    {
                        sinceReport = 0;
                        progress?.Report(new BorgExtractProgress(done, Math.Max(total, done), name));
                    }
                }
            }
        }

        File.SetLastWriteTimeUtc(destination, entry.ModificationTime.UtcDateTime);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(destination, entry.Mode & (UnixFileMode)0x1FF);
        return done;
    }

    /// <summary>Where an item lands: its path without the run's leading segments, below the run's folder; <c>null</c> if nowhere.</summary>
    internal static string? Destination(RestoreRun run, string name)
    {
        var segments = name.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
            return null;
        var kept = segments.Skip(run.StripComponents).ToArray();
        if (kept.Length == 0)
            return null;
        if (OperatingSystem.IsWindows() && kept.Any(segment => segment.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) >= 0))
            return null;
        return Path.Combine([run.TargetDirectory, .. kept]);
    }

    /// <summary>A folder above what the run restores (dropped with the leading segments): nothing to write, nothing to warn about.</summary>
    private static bool IsParentOfRun(RestoreRun run, string name) =>
        name.Split('/') is var segments && segments.Length <= run.StripComponents && !segments.Any(segment => segment is "" or "." or "..");

    private static void Prepare(string destination)
    {
        if (Path.GetDirectoryName(destination) is { Length: > 0 } folder)
            Directory.CreateDirectory(folder);
        if (File.Exists(destination) || new FileInfo(destination).LinkTarget is not null)
            File.Delete(destination);
    }

    /// <summary>borg's own warnings are English too: these read like them.</summary>
    private static class Messages
    {
        public const string PathNotAllowed = "path not allowed here";

        public const string BelowLink = "below a symbolic link, not restored";

        public const string LinkTargetMissing = "hard link target not restored";

        public const string KindNotRestored = "special file, not restored";
    }
}
