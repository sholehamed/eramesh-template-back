using System.Data;
using System.Data.Common;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;

namespace Server.Contact;

public sealed record ContactCursor(DateTime ReceivedUtc, Guid Id);
public sealed record ContactSummary(Guid Id, DateTime ReceivedUtc, string SenderName);
public sealed record ContactPage(IReadOnlyList<ContactSummary> Items, ContactCursor? Next);
public sealed record ContactDetails(Guid Id, DateTime ReceivedUtc, string SenderName,
    string? Email, string? Phone, string Message);

/// <summary>Platform storage only. Not registered as an HTTP endpoint.</summary>
public sealed class ContactInboxReader(DatabaseConfiguration database)
{
    private string Table => database.Provider switch
    {
        DatabaseProvider.PostgreSql => "public.foundation_contact_messages",
        DatabaseProvider.SqlServer => "dbo.foundation_contact_messages",
        _ => throw new NotSupportedException()
    };

    public async Task<ContactPage> ListAsync(int size, ContactCursor? before, CancellationToken ct)
    {
        if (size is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(size));
        if (before is not null && before.ReceivedUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Cursor must use UTC.", nameof(before));

        await using var db = (DbConnection)database.CreateConnection();
        await db.OpenAsync(ct);
        await using var command = db.CreateCommand();
        var pg = database.Provider == DatabaseProvider.PostgreSql;
        var filter = "";
        if (before is not null)
        {
            filter = " WHERE received_utc < @stamp OR (received_utc = @stamp AND id < @id)";
            Add(command, "stamp", pg ? DbType.DateTime : DbType.DateTime2, before.ReceivedUtc);
            Add(command, "id", DbType.Guid, before.Id);
        }
        command.CommandText = "SELECT id, received_utc, sender_name FROM " + Table + filter +
            " ORDER BY received_utc DESC, id DESC " +
            (pg ? "LIMIT @take" : "OFFSET 0 ROWS FETCH NEXT @take ROWS ONLY");
        Add(command, "take", DbType.Int32, size + 1);
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(command, ct);
        var rows = new List<ContactSummary>(size);
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == size)
                return new ContactPage(rows, new ContactCursor(rows[^1].ReceivedUtc, rows[^1].Id));
            rows.Add(new ContactSummary(reader.GetGuid(0), Utc(reader), reader.GetString(2)));
        }
        return new ContactPage(rows, null);
    }

    public async Task<ContactDetails?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = (DbConnection)database.CreateConnection();
        await db.OpenAsync(ct);
        await using var command = db.CreateCommand();
        command.CommandText = "SELECT id, received_utc, sender_name, email, phone, message_body FROM " + Table + " WHERE id = @id";
        Add(command, "id", DbType.Guid, id);
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(command, ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ContactDetails(reader.GetGuid(0), Utc(reader), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5));
    }

    private static DateTime Utc(DbDataReader reader) => DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
