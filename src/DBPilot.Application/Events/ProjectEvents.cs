using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Events;

public sealed record ProjectOpenedEvent(Guid ProjectId, string ProjectName) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}

public sealed record ProjectSavedEvent(Guid ProjectId, string ProjectName) : IEvent
{
    public DateTime OccurredOn { get; init; } = DateTime.UtcNow;
}
