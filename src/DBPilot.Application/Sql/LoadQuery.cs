using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record LoadQueryCommand(string FilePath) : ICommand<QueryDocument>;

public sealed class LoadQueryCommandHandler(IQueryDocumentStore store) : ICommandHandler<LoadQueryCommand, QueryDocument>
{
    public Task<QueryDocument> HandleAsync(LoadQueryCommand command, CancellationToken cancellationToken = default) =>
        store.LoadAsync(command.FilePath, cancellationToken);
}
