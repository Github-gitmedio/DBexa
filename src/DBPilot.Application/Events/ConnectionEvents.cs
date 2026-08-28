using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Events;

public sealed record ConnectionOpenedEvent(Guid ConnectionId, string ConnectionName) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}

public sealed record ConnectionClosedEvent(Guid ConnectionId, string ConnectionName) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}
