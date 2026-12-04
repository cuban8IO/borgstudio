using System.Formats.Tar;
using BorgStudio.Core.Borg;
using BorgStudio.Tests.TestSupport;

namespace BorgStudio.Tests.Borg;

/// <summary>Writing a server's tar stream like <c>borg extract</c>: leading segments dropped, unsafe paths refused, times kept.</summary>
public sealed class TarRestoreTests : IDisposable
{
    private static readonly DateTimeOffset Modified = new(2026, 11, 5, 10, 20, 30, TimeSpan.Zero);

    private readonly TemporaryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private static MemoryStream Tar(params (TarEntryType Type, string Name, string? Text, string? Link)[] entries)
    {
        var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var (type, name, text, link) in entries)
            {
                var entry = new PaxTarEntry(type, name) { ModificationTime = Modified };
                if (text is not null)
                    entry.DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                if (link is not null)
                    entry.LinkName = link;
                writer.WriteEntry(entry);
            }
        output.Position = 0;
        return output;
    }

    [Fact]
    public async Task Files_land_below_the_target_without_the_leading_folders()
    {
        var target = _directory.Combine("target");
        var tar = Tar(
            (TarEntryType.Directory, "home/", null, null),
            (TarEntryType.Directory, "home/me/", null, null),
            (TarEntryType.Directory, "home/me/Documents/", null, null),
            (TarEntryType.RegularFile, "home/me/Documents/letter.txt", "hello", null),
            (TarEntryType.HardLink, "home/me/Documents/copy.txt", null, "home/me/Documents/letter.txt"));
        var reports = new List<BorgExtractProgress>();

        var result = await TarRestore.ExtractAsync(tar, new RestoreRun(["home/me/Documents"], target, 2), 5, new SynchronousProgress<BorgExtractProgress>(reports.Add));

        Assert.True(result.Succeeded);
        Assert.Empty(result.Value!.Warnings);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(target, "Documents", "letter.txt")));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(target, "Documents", "copy.txt")));
        Assert.Equal(Modified, File.GetLastWriteTimeUtc(Path.Combine(target, "Documents", "letter.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, "home")));
        Assert.Equal(5, reports[^1].Done);
    }

    [Fact]
    public async Task Paths_leaving_the_target_are_refused_with_a_warning()
    {
        var target = _directory.Combine("target");
        var tar = Tar(
            (TarEntryType.RegularFile, "../evil.txt", "bad", null),
            (TarEntryType.RegularFile, "docs/../../evil2.txt", "bad", null),
            (TarEntryType.RegularFile, "docs/ok.txt", "fine", null));

        var result = await TarRestore.ExtractAsync(tar, new RestoreRun([], target, 0), 0);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.Value!.Warnings.Count);
        Assert.False(File.Exists(_directory.Combine("evil.txt")));
        Assert.False(File.Exists(_directory.Combine("evil2.txt")));
        Assert.Equal("fine", File.ReadAllText(Path.Combine(target, "docs", "ok.txt")));
    }

    [Fact]
    public async Task A_stream_that_breaks_off_is_a_connection_failure()
    {
        var full = Tar((TarEntryType.RegularFile, "big.bin", new string('x', 10_000), null)).ToArray();
        var broken = new MemoryStream(full[..2_000]);

        var result = await TarRestore.ExtractAsync(broken, new RestoreRun([], _directory.Combine("target"), 0), full.Length);

        Assert.Equal(BorgErrorKind.ConnectionFailed, result.Error?.Kind);
    }

    private sealed class SynchronousProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
