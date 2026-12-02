namespace BorgStudio.Plugins;

/// <summary>
/// Optional for an <see cref="IRepositoryProvider"/> whose service can clean up and check repositories itself (e.g. a
/// BorgStudio Server that has the passphrase). While it does, BorgStudio neither prunes, compacts nor checks the
/// repository; it hands the service the clean-up rules of its backup jobs instead.
/// </summary>
public interface IRepositoryMaintainer
{
    /// <summary>Whether the service cleans up and checks the repository now.</summary>
    /// <param name="values">The repository's provider values (keyed by <see cref="ProviderField.Key"/>).</param>
    /// <exception cref="RepositoryUnavailableException">Not known now (service unreachable): BorgStudio keeps what it knew.</exception>
    Task<bool> MaintainsAsync(IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken);

    /// <summary>Sets – or with <paramref name="retention"/> <c>null</c> removes – the rule for the archives starting with <paramref name="prefix"/>.</summary>
    /// <param name="prefix">The archives of one backup job from this computer, e.g. "Documents-laptop-".</param>
    /// <exception cref="RepositoryUnavailableException">Not now (service unreachable): tried again after the next backup.</exception>
    /// <exception cref="InvalidOperationException">The service refuses it (e.g. the account may not prune): the message tells why.</exception>
    Task SetRetentionAsync(IReadOnlyDictionary<string, string> values, string prefix, ArchiveRetention? retention, CancellationToken cancellationToken);
}

/// <summary>Which archives to keep, like <c>borg prune --keep-…</c>.</summary>
public sealed record ArchiveRetention(int Last, int Hourly, int Daily, int Weekly, int Monthly, int Yearly, int WithinDays);
