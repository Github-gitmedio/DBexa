namespace DBPilot.Shared.Messaging;

public interface IEvent
{
    DateTime OccurredOn { get; }
}
