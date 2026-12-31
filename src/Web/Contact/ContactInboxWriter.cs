using System.Data;
using System.Data.Common;
using FluentValidation;
using Infrastructure.Shared.Observability;
using Infrastructure.Shared.Persistence;

namespace Server.Contact;

/// <summary>Write-only platform storage. The caller must enforce public host and abuse controls.</summary>
public sealed class ContactInboxWriter(DatabaseConfiguration database)
{
    public async Task StoreAsync(ContactSubmission submission, CancellationToken ct)
    {
        await new ContactSubmissionValidator().ValidateAndThrowAsync(submission, ct);
        var value = submission.Normalize();
        await using var connection = (DbConnection)database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = database.Provider switch
        {
            DatabaseProvider.PostgreSql => "INSERT INTO public.foundation_contact_messages " + Fields,
            DatabaseProvider.SqlServer => "INSERT INTO dbo.foundation_contact_messages " + Fields,
            _ => throw new NotSupportedException()
        };
        Add("id", DbType.Guid, Guid.NewGuid());
        Add("sender", DbType.String, value.ContactName);
        Add("email", DbType.String, string.IsNullOrEmpty(value.ContactEmail) ? null : value.ContactEmail);
        Add("phone", DbType.String, string.IsNullOrEmpty(value.ContactPhone) ? null : value.ContactPhone);
        Add("body", DbType.String, value.ContactMessage);
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, ct);

        void Add(string name, DbType type, object? data)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = type;
            parameter.Value = data ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
    }

    private const string Fields = "(id, sender_name, email, phone, message_body) VALUES (@id, @sender, @email, @phone, @body)";
}
