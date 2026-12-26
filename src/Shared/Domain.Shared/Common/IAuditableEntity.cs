using Domain.Shared.Common.Events;

namespace Domain.Shared.Common
{
    public interface IAuditableEntity : IAuditable, IEntity, IHasDomainEvents
    {
    }
}
