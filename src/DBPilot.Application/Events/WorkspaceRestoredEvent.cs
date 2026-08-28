using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Events;

public sealed record WorkspaceRestoredEvent(Guid WorkspaceId) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}
