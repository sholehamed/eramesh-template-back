using Domain.Shared.Common.Events;

namespace Application.Shared.Abstractions.Messaging
{
    public interface IDomainEventHandler<in TDomainEvent>:INotificationHandler<TDomainEvent>
    where TDomainEvent : IDomainEvent
    {
    }
}
