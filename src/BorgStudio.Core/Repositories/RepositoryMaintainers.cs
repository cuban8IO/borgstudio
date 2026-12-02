using BorgStudio.Core.Backups;
using BorgStudio.Core.Plugins;
using BorgStudio.Plugins;

namespace BorgStudio.Core.Repositories;

/// <summary>
/// Whether a repository's service (BorgStudio Server) cleans it up and checks it instead of BorgStudio
/// (<see cref="RepositoryConfig.MaintainedByServer"/>), and handing it the clean-up rules of the backup jobs.
/// What the service last said is kept in repositories.json, for when it cannot be asked.
/// </summary>
public sealed class RepositoryMaintainers(PluginCatalog plugins, RepositoryStore repositories)
{
    /// <summary>How long a backup waits for the service's answer before going by what it knew.</summary>
    public static TimeSpan AskTimeout { get; set; } = TimeSpan.FromSeconds(15);

    private static readonly SemaphoreSlim Saving = new(1, 1);

    /// <summary>The service of the repository, if its provider has one.</summary>
    public (RepositoryConfig Repository, IRepositoryMaintainer Maintainer)? Find(Guid repositoryId) =>
        repositories.Load().Repositories.FirstOrDefault(repository => repository.Id == repositoryId) is { } repository
        && plugins.FindRepositoryProvider(repository.ProviderId) is IRepositoryMaintainer maintainer
            ? (repository, maintainer)
            : null;

    /// <summary>
    /// Asks the service whether it maintains the repository and keeps the answer; unreachable, what it said last counts.
    /// <c>false</c> for repositories without such a service.
    /// </summary>
    public async Task<bool> MaintainedAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        if (Find(repositoryId) is not var (repository, maintainer))
            return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AskTimeout);
            var maintains = await maintainer.MaintainsAsync(repository.ProviderValues, timeout.Token);
            await RememberAsync(repositoryId, maintains);
            return maintains;
        }
        catch (Exception exception) when (exception is RepositoryUnavailableException or OperationCanceledException or HttpRequestException
                                              && !cancellationToken.IsCancellationRequested)
        {
            return repository.MaintainedByServer;
        }
    }

    /// <summary>What was kept last about the repository (a backup asks the service and keeps its answer).</summary>
    public bool Remembered(RepositoryConfig repository) =>
        repositories.Load().Repositories.FirstOrDefault(candidate => candidate.Id == repository.Id)?.MaintainedByServer ?? repository.MaintainedByServer;

    /// <summary>Keeps what the service said (also after the editor or the server's card learned it).</summary>
    public async Task RememberAsync(Guid repositoryId, bool maintained)
    {
        await Saving.WaitAsync();
        try
        {
            var all = repositories.Load().Repositories;
            if (all.FirstOrDefault(repository => repository.Id == repositoryId) is not { } repository || repository.MaintainedByServer == maintained)
                return;
            repositories.Save(all.Select(existing => existing.Id == repositoryId ? existing with { MaintainedByServer = maintained } : existing));
        }
        finally
        {
            Saving.Release();
        }
    }

    /// <summary>
    /// Hands the service the job's clean-up rule for the archives it created here (see <see cref="BackupNames.RulePrefix"/>);
    /// a job without rules removes it. <c>null</c> when done, else why not (unreachable: tried again after the next backup).
    /// </summary>
    public async Task<string?> SetRetentionAsync(BackupJob job, string archiveName, CancellationToken cancellationToken)
    {
        if (Find(job.RepositoryId) is not var (repository, maintainer) || BackupNames.RulePrefix(job.Name, archiveName) is not { } prefix)
            return null;
        var retention = job.Retention is { HasRules: true } rules
            ? new ArchiveRetention(rules.Last, rules.Hourly, rules.Daily, rules.Weekly, rules.Monthly, rules.Yearly, rules.WithinDays)
            : null;
        try
        {
            await maintainer.SetRetentionAsync(repository.ProviderValues, prefix, retention, cancellationToken);
            return null;
        }
        catch (Exception exception) when (exception is RepositoryUnavailableException or InvalidOperationException or HttpRequestException)
        {
            return exception.Message;
        }
    }
}
