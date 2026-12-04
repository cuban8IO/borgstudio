namespace BorgStudio.Plugins;

/// <summary>
/// Optional for an <see cref="IRepositoryProvider"/> whose service can read the repository itself (e.g. a BorgStudio
/// Server that has the passphrase). BorgStudio then lists, browses and searches the archives through it, and restores
/// and mounts through it when the user chooses so – no borg on this computer needed for that.
/// </summary>
public interface IRepositoryReader
{
    /// <summary>The archives as the service read them; <c>null</c> if the service does not read this repository (then borg does).</summary>
    /// <param name="values">The repository's provider values (keyed by <see cref="ProviderField.Key"/>).</param>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    Task<RemoteArchiveList?> GetArchivesAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken);

    /// <summary>
    /// Every item of an archive, one line of <c>borg list --json-lines</c> each, handed to <paramref name="line"/>. Waits
    /// while the service still reads the archive; <paramref name="reading"/> tells how many items it read so far.
    /// </summary>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    /// <exception cref="InvalidOperationException">The service refuses (the message tells why).</exception>
    Task ReadContentsAsync(IReadOnlyDictionary<string, string> values, string archiveId, Action<string> line, IProgress<long>? reading,
        CancellationToken cancellationToken);

    /// <summary>
    /// The items at <paramref name="paths"/> (none: the whole archive) with their full paths, as a tar stream the service
    /// writes while it reads them. A stream that ends early throws.
    /// </summary>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    /// <exception cref="InvalidOperationException">The service refuses (the message tells why).</exception>
    Task<Stream> OpenTarAsync(IReadOnlyDictionary<string, string> values, string archiveId, IReadOnlyList<string> paths,
        CancellationToken cancellationToken);

    /// <summary>Mounts an archive (<paramref name="archiveId"/> <c>null</c>: the whole repository) on the service and shares it over SMB.</summary>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    /// <exception cref="InvalidOperationException">The service refuses (the message tells why).</exception>
    Task<RemoteMount> MountAsync(IReadOnlyDictionary<string, string> values, string? archiveId, CancellationToken cancellationToken);

    /// <summary>Unmounts what <see cref="MountAsync"/> mounted (nothing if it is gone already).</summary>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    Task UnmountAsync(IReadOnlyDictionary<string, string> values, string mountId, CancellationToken cancellationToken);

    /// <summary>How the user signs in to the service's SMB shares.</summary>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    Task<RemoteSmbAccess> GetSmbAccessAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken);

    /// <summary>Sets the user's SMB password on the service (BorgStudio keeps it to open the shares).</summary>
    /// <exception cref="RepositoryUnavailableException">The service cannot be reached now.</exception>
    /// <exception cref="InvalidOperationException">The service refuses it (e.g. too short; the message tells why).</exception>
    Task SetSmbPasswordAsync(IReadOnlyDictionary<string, string> values, string password, CancellationToken cancellationToken);
}

/// <summary>The archives of a repository the service reads, newest first.</summary>
/// <param name="CanReadContents">The user may look inside (browse, restore, mount); otherwise only the list.</param>
public sealed record RemoteArchiveList(bool CanReadContents, IReadOnlyList<RemoteArchive> Archives);

/// <summary>An archive as the service knows it.</summary>
/// <param name="Id">borg's archive id.</param>
/// <param name="AddedSize">What the archive added to the repository when it was made.</param>
public sealed record RemoteArchive(
    string Id,
    string Name,
    DateTimeOffset Start,
    string? Hostname = null,
    string? Username = null,
    string? Comment = null,
    TimeSpan? Duration = null,
    long? OriginalSize = null,
    long? CompressedSize = null,
    long? AddedSize = null,
    long? Files = null);

/// <summary>A mount on the service, shared over SMB.</summary>
/// <param name="Host">The service's host name, for signing in.</param>
/// <param name="SmbPath">The share as Windows opens it (\\host\share).</param>
/// <param name="SmbUrl">The share as macOS and Linux open it (smb://host/share).</param>
public sealed record RemoteMount(string Id, string? ArchiveName, string Host, string? SmbPath, string? SmbUrl, DateTimeOffset ExpiresAt);

/// <param name="Available">The service shares mounts over SMB.</param>
/// <param name="HasPassword">The user set an SMB password there.</param>
/// <param name="User">The name to sign in with.</param>
public sealed record RemoteSmbAccess(bool Available, bool HasPassword, string User, string Host);
