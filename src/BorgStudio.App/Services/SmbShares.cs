using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using BorgStudio.Plugins;

namespace BorgStudio.App.Services;

/// <summary>The share refused the user name or password.</summary>
public sealed class SmbSignInException(string message) : Exception(message);

/// <summary>Signs in to SMB shares of a server (a BorgStudio Server's mounts) and finds the folder the file manager opens.</summary>
public interface ISmbShares
{
    /// <summary>Connects the share with the user's name and password; the folder to open.</summary>
    /// <exception cref="SmbSignInException">Wrong user name or password.</exception>
    /// <exception cref="IOException">Not possible (the message tells why).</exception>
    Task<string> ConnectAsync(RemoteMount mount, string user, string password, CancellationToken cancellationToken);

    /// <summary>Disconnects the share (nothing if it is not connected).</summary>
    Task DisconnectAsync(RemoteMount mount);
}

/// <summary>
/// Windows: a connection to \\host\share without a drive letter (WNetAddConnection2: the password goes to Windows, not
/// on a command line). macOS: the share is mounted under /Volumes by AppleScript (the script comes on standard input).
/// Linux: GVfs mounts it (<c>gio mount</c> reads the password from standard input).
/// </summary>
public sealed class SmbShares : ISmbShares
{
    public async Task<string> ConnectAsync(RemoteMount mount, string user, string password, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
            return ConnectWindows(mount, user, password);
        if (OperatingSystem.IsMacOS())
            return await ConnectMacAsync(mount, user, password, cancellationToken);
        return await ConnectLinuxAsync(mount, user, password, cancellationToken);
    }

    public async Task DisconnectAsync(RemoteMount mount)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (mount.SmbPath is { } path)
                    _ = WNetCancelConnection2(path, 0, true);
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (await MacFolderAsync(mount, CancellationToken.None) is { } folder)
                    await RunAsync("umount", [folder], null, CancellationToken.None);
            }
            else if (mount.SmbUrl is { } url)
                await RunAsync("gio", ["mount", "-u", url], null, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or InvalidOperationException)
        {
            // Gone already, or the server unmounted it: nothing to do.
        }
    }

    // --- Windows ---

    private const int ResourceTypeDisk = 1;
    private const int ErrorAlreadyAssigned = 85;
    private const int ErrorInvalidPassword = 86;
    private const int ErrorSessionCredentialConflict = 1219;
    private const int ErrorLogonFailure = 1326;

    [SupportedOSPlatform("windows")]
    private static string ConnectWindows(RemoteMount mount, string user, string password)
    {
        var path = mount.SmbPath ?? throw new IOException("The server did not share the mount over SMB.");
        var resource = new NetResource { Type = ResourceTypeDisk, RemoteName = path };
        var result = WNetAddConnection2(ref resource, password, user, 0);
        return result switch
        {
            0 or ErrorAlreadyAssigned => path,
            // Connected to the server already (e.g. another share, same account): the share opens with that.
            ErrorSessionCredentialConflict => path,
            ErrorInvalidPassword or ErrorLogonFailure => throw new SmbSignInException(new Win32Exception(result).Message),
            _ => throw new IOException(new Win32Exception(result).Message),
        };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public string? LocalName;
        public string? RemoteName;
        public string? Comment;
        public string? Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    private static extern int WNetAddConnection2(ref NetResource resource, string? password, string? userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetCancelConnection2W")]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);

    // --- macOS ---

    private static async Task<string> ConnectMacAsync(RemoteMount mount, string user, string password, CancellationToken cancellationToken)
    {
        if (await MacFolderAsync(mount, cancellationToken) is { } mounted)
            return mounted;
        var url = mount.SmbUrl ?? throw new IOException("The server did not share the mount over SMB.");
        var script = $"mount volume \"{AppleScript(url)}\" as user name \"{AppleScript(user)}\" with password \"{AppleScript(password)}\"";
        var (code, output) = await RunAsync("osascript", ["-"], script, cancellationToken);
        if (code != 0)
            throw output.Contains("-5045", StringComparison.Ordinal) || output.Contains("-128", StringComparison.Ordinal) || output.Contains("password", StringComparison.OrdinalIgnoreCase)
                ? new SmbSignInException(output.Trim())
                : new IOException(output.Trim());
        return await MacFolderAsync(mount, cancellationToken) ?? throw new IOException(output.Trim());
    }

    /// <summary>Where macOS mounted the share ("//user@host/share on /Volumes/share (smbfs, …)").</summary>
    private static async Task<string?> MacFolderAsync(RemoteMount mount, CancellationToken cancellationToken)
    {
        if (mount.SmbUrl is null || !Uri.TryCreate(mount.SmbUrl, UriKind.Absolute, out var url))
            return null;
        var share = Uri.UnescapeDataString(url.AbsolutePath.Trim('/'));
        var (_, output) = await RunAsync("mount", [], null, cancellationToken);
        foreach (var line in output.Split('\n'))
        {
            var on = line.IndexOf(" on ", StringComparison.Ordinal);
            var type = line.LastIndexOf(" (smbfs", StringComparison.Ordinal);
            if (on < 0 || type < on)
                continue;
            var source = line[..on];
            if (source.EndsWith($"@{url.Host}/{share}", StringComparison.OrdinalIgnoreCase)
                || source.EndsWith($"//{url.Host}/{share}", StringComparison.OrdinalIgnoreCase))
                return line[(on + 4)..type];
        }
        return null;
    }

    private static string AppleScript(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    // --- Linux ---

    private static async Task<string> ConnectLinuxAsync(RemoteMount mount, string user, string password, CancellationToken cancellationToken)
    {
        var url = mount.SmbUrl ?? throw new IOException("The server did not share the mount over SMB.");
        var folder = LinuxFolder(mount);
        if (folder is not null && Directory.Exists(folder))
            return folder;

        // gio asks for the user, the domain and the password, one line each.
        var (code, output) = await RunAsync("gio", ["mount", url], $"{user}\nWORKGROUP\n{password}\n", cancellationToken);
        if (code != 0 && !output.Contains("already mounted", StringComparison.OrdinalIgnoreCase))
            throw output.Contains("denied", StringComparison.OrdinalIgnoreCase) || output.Contains("password", StringComparison.OrdinalIgnoreCase)
                ? new SmbSignInException(output.Trim())
                : new IOException(output.Trim());
        return folder is not null && Directory.Exists(folder) ? folder : url;
    }

    /// <summary>GVfs puts the share at /run/user/&lt;uid&gt;/gvfs/smb-share:server=host,share=name.</summary>
    private static string? LinuxFolder(RemoteMount mount)
    {
        if (mount.SmbUrl is null || !Uri.TryCreate(mount.SmbUrl, UriKind.Absolute, out var url)
            || Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is not { Length: > 0 } runtime)
            return null;
        var share = Uri.UnescapeDataString(url.AbsolutePath.Trim('/')).ToLowerInvariant();
        return Path.Combine(runtime, "gvfs", $"smb-share:server={url.Host.ToLowerInvariant()},share={share}");
    }

    /// <summary>Runs a program; what it wrote (output and errors) and its exit code.</summary>
    private static async Task<(int Code, string Output)> RunAsync(string program, IReadOnlyList<string> arguments, string? input,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start) ?? throw new IOException($"{program} could not be started.");
            if (input is not null)
                await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return (process.ExitCode, await output + await error);
        }
        catch (Win32Exception exception)
        {
            throw new IOException($"{program}: {exception.Message}", exception);
        }
    }
}
