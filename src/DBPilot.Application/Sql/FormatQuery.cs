using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record FormatQueryCommand(string SqlText) : ICommand<string>;

public sealed class FormatQueryCommandHandler(ISqlFormatter formatter) : ICommandHandler<FormatQueryCommand, string>
{
    public Task<string> HandleAsync(FormatQueryCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(formatter.Format(command.SqlText));
}
