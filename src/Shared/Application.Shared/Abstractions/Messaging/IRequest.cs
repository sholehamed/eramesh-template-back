namespace Application.Shared.Abstractions.Messaging
{
    public interface IRequest
    {
    }
    public interface IRequest<out TResponse>
    {
    }
}
