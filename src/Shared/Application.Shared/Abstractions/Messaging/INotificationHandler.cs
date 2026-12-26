using Domain.Shared.Common.Events;

namespace Application.Shared.Abstractions.Messaging
{
    public interface INotificationHandler<in TNotification>
    where TNotification : INotification
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }
}
