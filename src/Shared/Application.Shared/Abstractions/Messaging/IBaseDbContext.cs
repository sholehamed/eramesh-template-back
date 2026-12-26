namespace Application.Shared.Abstractions.Messaging
{
    public interface IBaseDbContext
    {
        Task<int> SaveChangesAsync(CancellationToken cancellationToken=default);

    }
}
