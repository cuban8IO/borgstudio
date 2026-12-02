using BorgStudio.Plugins;
using BorgStudio.Providers.Server.Resources;

namespace BorgStudio.Providers.Server;

/// <summary>
/// The server's maintenance: with the passphrase the BorgStudio Server cleans up and checks the repository itself; BorgStudio
/// then hands it the rules of its backup jobs and starts checks there instead of running borg.
/// </summary>
public sealed partial class ServerProvider
{
    /// <summary>The server's maintenance of the repository.</summary>
    /// <exception cref="ServerException" />
    public Task<ServerMaintenanceInfo> GetMaintenanceAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken) =>
        ClientFor(Value(values, ServerKey)).GetMaintenanceAsync(RepositoryId(values), cancellationToken);

    /// <summary>How often the server checks by itself, e.g. the interval this computer used before.</summary>
    /// <exception cref="ServerException" />
    public Task SetCheckScheduleAsync(IReadOnlyDictionary<string, string> values, int? checkEveryDays, int? verifyDataEveryDays,
        CancellationToken cancellationToken) =>
        ClientFor(Value(values, ServerKey)).SetCheckScheduleAsync(RepositoryId(values), checkEveryDays, verifyDataEveryDays, cancellationToken);

    /// <summary>Has the server check the repository (thoroughly: reading all data); it starts once no backup uses it.</summary>
    /// <exception cref="ServerException" />
    public Task StartServerCheckAsync(IReadOnlyDictionary<string, string> values, bool verifyData, CancellationToken cancellationToken) =>
        ClientFor(Value(values, ServerKey)).StartMaintenanceAsync(RepositoryId(values), verifyData ? "verifyData" : "check", cancellationToken);

    public async Task<bool> MaintainsAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
    {
        try
        {
            return (await GetRepositoryAsync(values, cancellationToken)).ServerReads;
        }
        catch (ServerException exception)
        {
            throw new RepositoryUnavailableException(exception.Message);
        }
    }

    public async Task SetRetentionAsync(IReadOnlyDictionary<string, string> values, string prefix, ArchiveRetention? retention,
        CancellationToken cancellationToken)
    {
        try
        {
            var client = ClientFor(Value(values, ServerKey));
            if (retention is null)
                await client.RemovePruneRuleAsync(RepositoryId(values), prefix, cancellationToken);
            else
                await client.SetPruneRuleAsync(RepositoryId(values), new ServerPruneRule(prefix, retention.Last, retention.Hourly, retention.Daily,
                    retention.Weekly, retention.Monthly, retention.Yearly, retention.WithinDays), cancellationToken);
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

    /// <exception cref="ServerException"><see cref="ServerProblem.NotFound"/> without a repository id.</exception>
    private static Guid RepositoryId(IReadOnlyDictionary<string, string> values) =>
        Guid.TryParse(Value(values, RepositoryIdKey), out var id) ? id : throw new ServerException(ServerProblem.NotFound, Strings.RepositoryNotFound);
}
