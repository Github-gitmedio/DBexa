namespace DBPilot.Shared.Messaging;

public interface IEventBus
{
    Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default) where TEvent : IEvent;

    void Subscribe<TEvent>(IEventHandler<TEvent> handler) where TEvent : IEvent;

    void Unsubscribe<TEvent>(IEventHandler<TEvent> handler) where TEvent : IEvent;
}
