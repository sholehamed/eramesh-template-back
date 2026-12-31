namespace Modules.System.Identity.Application.Abstractions;

public sealed record ContactCursor(DateTime ReceivedUtc, Guid Id);
public sealed record ContactSummary(Guid Id, DateTime ReceivedUtc, string SenderName);
public sealed record ContactPage(IReadOnlyList<ContactSummary> Items, ContactCursor? Next);
public sealed record ContactDetails(Guid Id, DateTime ReceivedUtc, string SenderName,
    string? Email, string? Phone, string Message);

public interface IContactInboxReader
{
    Task<ContactPage> ListAsync(int size, ContactCursor? before, CancellationToken ct);
    Task<ContactDetails?> FindAsync(Guid id, CancellationToken ct);
}
