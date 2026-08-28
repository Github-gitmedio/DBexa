namespace DBPilot.Shared.Messaging;

public interface ICommand
{
}

public interface ICommand<TResult>
{
}

public interface IUndoableCommand : ICommand
{
    Task UndoAsync(CancellationToken cancellationToken = default);
}
