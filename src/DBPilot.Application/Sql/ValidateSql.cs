using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record ValidateSqlCommand(string SqlText) : ICommand<IReadOnlyList<string>>;

public sealed class ValidateSqlCommandHandler(ISqlValidator validator) : ICommandHandler<ValidateSqlCommand, IReadOnlyList<string>>
{
    public Task<IReadOnlyList<string>> HandleAsync(ValidateSqlCommand command, CancellationToken cancellationToken = default) =>
        Task.FromResult(validator.Validate(command.SqlText));
}
