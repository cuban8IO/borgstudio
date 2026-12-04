using BorgStudio.Plugins;

namespace BorgStudio.Providers.Server;

/// <summary>
/// Restoring through the server: when the BorgStudio Server has the passphrase it reads the repository itself, so
/// BorgStudio lists, browses and searches the archives there, and restores and mounts through it when the user chooses
/// so – no borg over SSH needed for that.
/// </summary>
public sealed partial class ServerProvider : IRepositoryReader
{
    /// <summary>How long to wait before asking again while the server reads an archive's contents.</summary>
    public static TimeSpan ContentsPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public async Task<RemoteArchiveList?> GetArchivesAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
    {
        try
        {
            var list = await ClientFor(Value(values, ServerKey)).GetArchivesAsync(RepositoryId(values), cancellationToken);
            return list.ServerReads
                ? new RemoteArchiveList(list.CanReadContents, [.. list.Archives.Select(archive => new RemoteArchive(
                    archive.Id, archive.Name, archive.Start, archive.Hostname, archive.Username, archive.Comment,
                    archive.DurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null,
                    archive.OriginalSize, archive.CompressedSize, archive.AddedSize, archive.Files))])
                : null;
        }
        catch (ServerException exception) when (exception.Problem == ServerProblem.NotFound)
        {
            return null;
        }
        catch (ServerException exception)
        {
            throw new RepositoryUnavailableException(exception.Message);
        }
    }

    public Task ReadContentsAsync(IReadOnlyDictionary<string, string> values, string archiveId, Action<string> line, IProgress<long>? reading,
        CancellationToken cancellationToken) =>
        CallAsync(async () =>
        {
            var client = ClientFor(Value(values, ServerKey));
            var id = RepositoryId(values);
            while (await client.ReadContentsAsync(id, archiveId, line, cancellationToken) is { } read)
            {
                reading?.Report(read);
                await Task.Delay(ContentsPollInterval, cancellationToken);
            }
            return true;
        });

    public Task<Stream> OpenTarAsync(IReadOnlyDictionary<string, string> values, string archiveId, IReadOnlyList<string> paths,
        CancellationToken cancellationToken) =>
        CallAsync(() => ClientFor(Value(values, ServerKey)).OpenTarAsync(RepositoryId(values), archiveId, paths, cancellationToken));

    public Task<RemoteMount> MountAsync(IReadOnlyDictionary<string, string> values, string? archiveId, CancellationToken cancellationToken) =>
        CallAsync(async () =>
        {
            var server = Value(values, ServerKey);
            var mount = await ClientFor(server).MountAsync(RepositoryId(values), archiveId, cancellationToken);
            return new RemoteMount(mount.Id.ToString(), mount.ArchiveName, HostOf(server), mount.SmbPath, mount.SmbUrl, mount.ExpiresAt);
        });

    public Task UnmountAsync(IReadOnlyDictionary<string, string> values, string mountId, CancellationToken cancellationToken) =>
        CallAsync(async () =>
        {
            if (Guid.TryParse(mountId, out var id))
                await ClientFor(Value(values, ServerKey)).UnmountAsync(RepositoryId(values), id, cancellationToken);
            return true;
        });

    public Task<RemoteSmbAccess> GetSmbAccessAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken) =>
        CallAsync(async () =>
        {
            var server = Value(values, ServerKey);
            var access = await ClientFor(server).GetSmbAsync(cancellationToken);
            return new RemoteSmbAccess(access.Available, access.HasPassword, access.User, HostOf(server));
        });

    public Task SetSmbPasswordAsync(IReadOnlyDictionary<string, string> values, string password, CancellationToken cancellationToken) =>
        CallAsync(async () =>
        {
            await ClientFor(Value(values, ServerKey)).SetSmbPasswordAsync(password, cancellationToken);
            return true;
        });

    /// <summary>The host the shares are on: the one BorgStudio talks to.</summary>
    private static string HostOf(string server) => Uri.TryCreate(server, UriKind.Absolute, out var uri) ? uri.Host : server;

    /// <summary>What the server refuses becomes <see cref="InvalidOperationException"/>, not reaching it <see cref="RepositoryUnavailableException"/>.</summary>
    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ServerException exception) when (exception.Problem is ServerProblem.Rejected or ServerProblem.NotFound)
        {
            throw new InvalidOperationException(exception.Message);
        }
        catch (ServerException exception)
        {
            throw new RepositoryUnavailableException(exception.Message);
        }
    }
}
