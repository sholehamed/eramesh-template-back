namespace Domain.Shared.Common.Events
{
    public interface INotification
    {
    }
    public interface IDomainEvent:INotification
    {
        DateTime OccurredOn { get; }
    }
}
