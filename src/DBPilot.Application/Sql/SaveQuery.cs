using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record SaveQueryCommand(QueryDocument Document, string FilePath) : ICommand;

public sealed class SaveQueryCommandHandler(IQueryDocumentStore store) : ICommandHandler<SaveQueryCommand>
{
    public Task HandleAsync(SaveQueryCommand command, CancellationToken cancellationToken = default) =>
        store.SaveAsync(command.Document, command.FilePath, cancellationToken);
}
