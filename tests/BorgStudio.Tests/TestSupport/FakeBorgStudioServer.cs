using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BorgStudio.Providers.Server;

namespace BorgStudio.Tests.TestSupport;

/// <summary>
/// The interface of a BorgStudio Server (/api/v1) in memory: pairing, repositories, keys, reports. One account
/// ("alice"); its token is <see cref="Token"/> once the pairing is approved.
/// </summary>
public sealed class FakeBorgStudioServer : HttpMessageHandler
{
    public const string Url = "https://backup.test:8443/";
    public const string Token = "bss_test-token";
    public const string HostKey = "SHA256:serverhostkeyfingerprint0000000000000000000";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Guid DeviceId { get; } = Guid.NewGuid();

    public Guid DatastoreId { get; } = Guid.NewGuid();

    /// <summary>The repositories the account may use.</summary>
    public List<ServerRepository> Repositories { get; } = [];

    /// <summary>The passphrase the server's borg opens the repositories with (it checks a stored one against it).</summary>
    public string RepositoryPassphrase { get; set; } = "secret";

    /// <summary>Repository id → the passphrase stored for the server to read it.</summary>
    public Dictionary<Guid, string> StoredPassphrases { get; } = [];

    /// <summary>Repository id → the public key registered for this computer.</summary>
    public Dictionary<Guid, string> Keys { get; } = [];

    /// <summary>The reports received (their JSON).</summary>
    public List<JsonObject> Reports { get; } = [];

    /// <summary>Repository id → the backup jobs this computer reported last (their JSON).</summary>
    public Dictionary<Guid, JsonArray> Jobs { get; } = [];

    /// <summary>Repository id → the prune rules by prefix (their JSON), as apps set them.</summary>
    public Dictionary<Guid, Dictionary<string, JsonObject>> PruneRules { get; } = [];

    /// <summary>Repository id → how often the server checks by itself.</summary>
    public Dictionary<Guid, int?> CheckEveryDays { get; } = [];

    /// <summary>Checks and other maintenance apps started.</summary>
    public List<(Guid Repository, string Kind)> MaintenanceRuns { get; } = [];

    /// <summary>Repository id → the server's last check.</summary>
    public Dictionary<Guid, ServerCheck> LastChecks { get; } = [];

    public List<(HttpMethod Method, string Path, string? Token)> Requests { get; } = [];

    /// <summary>Repository id → its archives as the server read them (only listed if the server reads the repository).</summary>
    public Dictionary<Guid, List<ServerArchive>> Archives { get; } = [];

    /// <summary>The account may look inside the archives.</summary>
    public bool CanReadContents { get; set; } = true;

    /// <summary>What every archive contains: (type, path, size), as borg lists it.</summary>
    public List<(string Type, string Path, long Size)> Contents { get; set; } = FakeBorg.DefaultContents;

    /// <summary>How often the contents answer "still indexing" first.</summary>
    public int ContentsPendingPolls { get; set; }

    /// <summary>The paths of every tar asked for.</summary>
    public List<IReadOnlyList<string>> TarRequests { get; } = [];

    /// <summary>The mounts made (and kept) on the server.</summary>
    public List<ServerMount> Mounts { get; } = [];

    public List<Guid> Unmounted { get; } = [];

    /// <summary>Samba is set up on the server.</summary>
    public bool SmbAvailable { get; set; } = true;

    /// <summary>The user's SMB password, once set.</summary>
    public string? SmbPassword { get; set; }

    /// <summary>How the pairing ends: "approved", "denied" or "expired"; <see cref="PendingPolls"/> answers "pending" first.</summary>
    public string PairingDecision { get; set; } = "approved";

    public int PendingPolls { get; set; }

    /// <summary>The token is no longer valid (revoked on the server).</summary>
    public bool Revoked { get; set; }

    /// <summary>Nothing answers.</summary>
    public bool Unreachable { get; set; }

    public bool MayCreate { get; set; } = true;

    public bool Unpaired { get; private set; }

    /// <summary>Adds a repository on the server the account may use.</summary>
    public ServerRepository AddRepository(string name, long used = 0, long? quota = null, string access = "full", bool isOwner = true,
        bool participantsHidden = false)
    {
        var id = Guid.NewGuid();
        var repository = new ServerRepository(id, isOwner ? "alice" : "bob", name, $"{(isOwner ? "alice" : "bob")}/{name}", access, isOwner,
            SshUrl(id), used, quota, DateTimeOffset.UtcNow, "data", 400L << 30, null,
            participantsHidden ? null : new ServerLastAccess(new DateTimeOffset(2026, 11, 20, 8, 30, 0, TimeSpan.Zero), "bob", "laptop"),
            participantsHidden ? [] : [new ServerParticipant(isOwner ? "alice" : "bob", "full", true), new ServerParticipant("carol", "appendOnly", false)],
            false, participantsHidden, ServerReads: false, CanManageServerReading: isOwner);
        Repositories.Add(repository);
        return repository;
    }

    public static string SshUrl(Guid id) => $"ssh://borgstudio@backup.test:2222/./{id:N}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Unreachable)
            throw new HttpRequestException("Connection refused");
        var path = request.RequestUri!.AbsolutePath;
        var token = request.Headers.Authorization?.Parameter;
        Requests.Add((request.Method, path, token));
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
        const string api = "/api/v1/";
        if (!path.StartsWith(api, StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        path = path[api.Length..];

        if (path == "pairing" && request.Method == HttpMethod.Post)
            return Answer(new PairingStart("pairing-secret", "ABCD-EFGH", $"{Url}pair", $"{Url}pair?code=ABCD-EFGH",
                DateTimeOffset.UtcNow.AddMinutes(10), 0));
        if (path == "pairing/complete")
        {
            if (body?["pairingCode"]?.GetValue<string>() != "pairing-secret")
                return Answer(new PairingState("expired", null, null, null), HttpStatusCode.Gone);
            if (PendingPolls > 0)
            {
                PendingPolls--;
                return Answer(new PairingState("pending", null, null, null), HttpStatusCode.Accepted);
            }
            return PairingDecision switch
            {
                "approved" => Approve(),
                "denied" => Answer(new PairingState("denied", null, null, null), HttpStatusCode.Forbidden),
                _ => Answer(new PairingState("expired", null, null, null), HttpStatusCode.Gone),
            };
        }

        if (token != Token || Revoked || Unpaired)
            return Error(HttpStatusCode.Unauthorized, "unauthorized", "A valid token is needed.");

        var ssh = new ServerSsh("backup.test", 2222, "borgstudio", "running", null, [new ServerHostKey("ssh-ed25519", HostKey, "ssh-ed25519 AAAA")]);
        if (path == "server")
            return Answer(new ServerInfo("Backup Server", "0.5.0", "alice", DeviceId, ssh));
        if (path == "datastores")
            return Answer(new DatastoreList(MayCreate, Repositories.Sum(r => r.UsedBytes), 100L << 30,
                [new ServerDatastore(DatastoreId, "data", 400L << 30), new ServerDatastore(Guid.NewGuid(), "nas", 2L << 40)]));
        if (path == "device" && request.Method == HttpMethod.Delete)
        {
            Unpaired = true;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (path == "repositories" && request.Method == HttpMethod.Get)
            return Answer(Repositories);
        if (path == "smb")
            return Answer(new ServerSmbAccess(SmbAvailable, SmbPassword is not null, "alice", "backup.test", null));
        if (path == "smb/password" && request.Method == HttpMethod.Put)
        {
            var password = body!["password"]!.GetValue<string>();
            if (password.Length < 8)
                return Error((HttpStatusCode)422, "rejected", "The password needs at least 8 characters.");
            SmbPassword = password;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (path == "repositories" && request.Method == HttpMethod.Post)
        {
            if (!MayCreate)
                return Error((HttpStatusCode)422, "rejected", "You may not create repositories.");
            var created = AddRepository(body!["name"]!.GetValue<string>(), quota: body["quotaBytes"]?.GetValue<long?>());
            return Answer(created, HttpStatusCode.Created);
        }

        var parts = path.Split('/');
        if (parts is ["repositories", var idText, ..] && Guid.TryParse(idText, out var id))
        {
            var repository = Repositories.FirstOrDefault(r => r.Id == id);
            if (repository is null)
                return Error(HttpStatusCode.NotFound, "not_found", "The repository does not exist or this account has no access to it.");
            switch (parts)
            {
                case [_, _] when request.Method == HttpMethod.Get:
                    return Answer(repository with
                    {
                        ServerReads = StoredPassphrases.ContainsKey(id),
                        LastServerCheck = LastChecks.TryGetValue(id, out var last) ? last : repository.LastServerCheck,
                    });
                case [_, _, "maintenance"] when request.Method == HttpMethod.Get:
                    return Answer(new ServerMaintenanceInfo(StoredPassphrases.ContainsKey(id), !repository.IsAppendOnly, repository.CanManageServerReading,
                        CheckEveryDays.GetValueOrDefault(id), null, null, null,
                        [.. PruneRules.GetValueOrDefault(id)?.Values.Select(rule => rule.Deserialize<ServerPruneRule>(Json)!) ?? []],
                        LastChecks.GetValueOrDefault(id), null));
                case [_, _, "maintenance", "rules"] when repository.IsAppendOnly:
                    return Error((HttpStatusCode)422, "rejected", "Append-only access cannot prune.");
                case [_, _, "maintenance", "rules"] when request.Method == HttpMethod.Put:
                    (PruneRules.TryGetValue(id, out var rules) ? rules : PruneRules[id] = [])[body!["prefix"]!.GetValue<string>()] = body;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "maintenance", "rules"] when request.Method == HttpMethod.Delete:
                    var prefix = Uri.UnescapeDataString(request.RequestUri!.Query.TrimStart('?').Split('=', 2)[1]);
                    PruneRules.GetValueOrDefault(id)?.Remove(prefix);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "maintenance", "checks"] when !repository.CanManageServerReading:
                    return Error((HttpStatusCode)422, "rejected", "Only the owner and administrators may do that.");
                case [_, _, "maintenance", "checks"] when request.Method == HttpMethod.Put:
                    CheckEveryDays[id] = body!["checkEveryDays"]?.GetValue<int?>();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "maintenance", "runs"] when request.Method == HttpMethod.Post:
                    MaintenanceRuns.Add((id, body!["kind"]!.GetValue<string>()));
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "key"] when !repository.CanManageServerReading:
                    return Error((HttpStatusCode)422, "rejected", "Only the owner and administrators may do that.");
                case [_, _, "key"] when request.Method == HttpMethod.Put:
                    var passphrase = body!["passphrase"]?.GetValue<string>() ?? "";
                    if (passphrase != RepositoryPassphrase)
                        return Error((HttpStatusCode)422, "rejected", "The passphrase does not open the repository.");
                    StoredPassphrases[id] = passphrase;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "key"] when request.Method == HttpMethod.Delete:
                    StoredPassphrases.Remove(id);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "ssh-key"] when request.Method == HttpMethod.Put:
                    Keys[id] = body!["publicKey"]!.GetValue<string>();
                    return Answer(new SshKeyRegistration(SshUrl(id), ssh));
                case [_, _, "reports"] when request.Method == HttpMethod.Post:
                    var kind = body!["kind"]?.GetValue<string>();
                    if (kind is not ("backup" or "check" or "prune" or "compact" or "archives"))
                        return Error(HttpStatusCode.BadRequest, "invalid_request", "kind or outcome is unknown.");
                    if (kind == "archives" && body["archiveList"] is null)
                        return Error(HttpStatusCode.BadRequest, "invalid_request", "archiveList is missing.");
                    Reports.Add(body);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "jobs"] when request.Method == HttpMethod.Put:
                    Jobs[id] = body!["jobs"]!.AsArray();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case [_, _, "archives"] when request.Method == HttpMethod.Get:
                    var reads = StoredPassphrases.ContainsKey(id);
                    return Answer(new ServerArchiveList(reads, reads && CanReadContents, reads ? DateTimeOffset.UtcNow : null,
                        reads ? Archives.GetValueOrDefault(id) ?? [] : []));
                case [_, _, "archives", var archiveId, "contents"] when request.Method == HttpMethod.Get:
                    if (!CanReadContents)
                        return Error((HttpStatusCode)422, "rejected", "This access may not look inside the archives.");
                    if (Archives.GetValueOrDefault(id)?.Any(archive => archive.Id == Uri.UnescapeDataString(archiveId)) != true)
                        return Error(HttpStatusCode.NotFound, "not_found", "The archive does not exist.");
                    if (ContentsPendingPolls > 0)
                    {
                        ContentsPendingPolls--;
                        return Answer(new { indexed = false, indexingItems = 2 }, HttpStatusCode.Accepted);
                    }
                    var lines = string.Concat(Contents.Select(entry => JsonSerializer.Serialize(new
                    {
                        type = entry.Type, mode = entry.Type == "d" ? "drwxr-xr-x" : "-rw-r--r--", path = entry.Path, size = entry.Size,
                        mtime = "2026-11-05T10:20:30.000000", linktarget = entry.Type == "l" ? "letter.txt" : "",
                    }) + "\n"));
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(lines, System.Text.Encoding.UTF8, "application/x-ndjson") };
                case [_, _, "archives", _, "tar"] when request.Method == HttpMethod.Get:
                    var paths = request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                        .Select(pair => pair.Split('=', 2)).Where(pair => pair[0] == "path").Select(pair => Uri.UnescapeDataString(pair[1])).ToList();
                    TarRequests.Add(paths);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Tar(paths)) };
                case [_, _, "mounts"] when request.Method == HttpMethod.Post:
                    var mountedId = body!["archiveId"]?.GetValue<string>();
                    var existing = Mounts.FindIndex(mount => mount.ArchiveId == mountedId);
                    var share = $"bs-{Mounts.Count + 1}";
                    var mount = existing >= 0
                        ? Mounts[existing] with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30) }
                        : new ServerMount(Guid.NewGuid(), mountedId, Archives.GetValueOrDefault(id)?.FirstOrDefault(archive => archive.Id == mountedId)?.Name,
                            share, $@"\\backup.test\{share}", $"smb://backup.test/{share}", "alice", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(30));
                    if (existing >= 0)
                        Mounts[existing] = mount;
                    else
                        Mounts.Add(mount);
                    return Answer(mount, existing >= 0 ? HttpStatusCode.OK : HttpStatusCode.Created);
                case [_, _, "mounts", var mountId] when request.Method == HttpMethod.Delete:
                    Unmounted.Add(Guid.Parse(mountId));
                    Mounts.RemoveAll(mount => mount.Id == Guid.Parse(mountId));
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        }
        return Error(HttpStatusCode.NotFound, "not_found", "There is no such interface.");
    }

    /// <summary>The files below <paramref name="paths"/> (all if none) with their folders, each with the text "from server".</summary>
    private byte[] Tar(IReadOnlyList<string> paths)
    {
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (type, path, _) in Contents)
            {
                if (paths.Count > 0 && !paths.Any(prefix => path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal)))
                    continue;
                if (type == "d")
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, path + "/"));
                else if (type == "-")
                    writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path)
                    {
                        DataStream = new MemoryStream("from server"u8.ToArray()),
                        ModificationTime = new DateTimeOffset(2026, 11, 5, 10, 20, 30, TimeSpan.Zero),
                    });
            }
        }
        return output.ToArray();
    }

    /// <summary>A new pairing: the token works again (it stands for the new one).</summary>
    private HttpResponseMessage Approve()
    {
        Revoked = false;
        Unpaired = false;
        return Answer(new PairingState("approved", Token, DeviceId, "alice"));
    }

    private static HttpResponseMessage Answer<T>(T value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value, options: Json) };

    private static HttpResponseMessage Error(HttpStatusCode status, string error, string message) =>
        Answer(new { error, message }, status);
}

/// <summary>Secrets in memory (instead of the vault); <see cref="Locked"/> makes reading fail like a locked vault.</summary>
public sealed class MemoryServerSecrets : IServerSecrets
{
    public Dictionary<string, string> Values { get; } = [];

    public bool Locked { get; set; }

    public string? Get(string name) => Locked ? null : Values.GetValueOrDefault(name);

    public void Set(string name, string value) => Values[name] = value;

    public void Remove(string name) => Values.Remove(name);
}
