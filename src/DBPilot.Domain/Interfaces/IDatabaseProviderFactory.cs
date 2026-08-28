using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Resolves the concrete <see cref="IDatabaseProvider"/> implementation for a given
/// engine type, keeping callers decoupled from any specific provider assembly.
/// </summary>
public interface IDatabaseProviderFactory
{
    IDatabaseProvider Create(DatabaseProviderType providerType);
}
