using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadDataTypeCatalogCommand(DatabaseProviderType ProviderType)
    : ICommand<IReadOnlyList<DataTypeDefinition>>;

public sealed class LoadDataTypeCatalogCommandHandler(IDataTypeCatalogProvider catalogProvider)
    : ICommandHandler<LoadDataTypeCatalogCommand, IReadOnlyList<DataTypeDefinition>>
{
    public Task<IReadOnlyList<DataTypeDefinition>> HandleAsync(LoadDataTypeCatalogCommand command, CancellationToken cancellationToken = default) =>
        catalogProvider.GetDataTypesAsync(command.ProviderType, cancellationToken);
}
