using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Events;

public sealed record QueryExecutedEvent(Guid ConnectionId, string SqlText, TimeSpan Duration, bool Succeeded) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}

public sealed record QueryCancelledEvent(Guid ExecutionId) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}
