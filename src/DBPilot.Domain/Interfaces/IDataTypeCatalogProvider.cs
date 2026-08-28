using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Loads the externally-configured (JSON, per engine) catalog of data types offered when
/// editing a column, so the list isn't hardcoded and can be extended without recompiling.
/// </summary>
public interface IDataTypeCatalogProvider
{
    Task<IReadOnlyList<DataTypeDefinition>> GetDataTypesAsync(DatabaseProviderType providerType, CancellationToken cancellationToken = default);
}
