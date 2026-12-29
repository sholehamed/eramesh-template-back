using Infrastructure.Shared.Persistence;
using Infrastructure.Shared.Observability;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using NpgsqlTypes;
using Microsoft.Extensions.Hosting;
using Modules.System.Bff;

namespace Server.Bff;

/// <summary>
/// Durable PostgreSQL session store. Read committed UPDATE rechecks the row
/// predicate after a competing writer commits. Renewal never inserts a row;
/// both logout and subject revocation erase ciphertext atomically.
/// </summary>
public sealed class PostgreSqlBffAtomicTicketStore(
    string connectionString,
    IDataProtectionProvider dataProtectionProvider) : IBffAtomicTicketStore, IBffAccountSessionRevoker
{
    private const string AbsoluteExpiryProperty = ".bff.absolute_expires_utc";
    private static readonly TimeSpan MaximumLifetime = TimeSpan.FromHours(24);
    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(
        "Foundation", "Bff", "TicketStore", "v1");

    public Task<string> StoreAsync(AuthenticationTicket ticket)
        => StoreAsync(ticket, CancellationToken.None);

    public async Task<string> StoreAsync(
        AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var subject = ReadSubject(ticket);
        var now = DateTimeOffset.UtcNow;
        // AuthenticationProperties serializes dates to whole seconds. Normalize
        // before deriving the protected absolute deadline and database values.
        var issued = DateTimeOffset.FromUnixTimeSeconds((ticket.Properties.IssuedUtc ?? now).ToUnixTimeSeconds());
        if (issued > now.AddMinutes(5))
            throw new InvalidOperationException("Cannot issue a BFF session in the future.");
        var absolute = issued.Add(MaximumLifetime);
        if (absolute <= now)
            throw new InvalidOperationException("The absolute BFF session lifetime has elapsed.");
        ticket.Properties.IssuedUtc = issued;
        ticket.Properties.Items[BffDefaults.BranchPreferenceBindingProperty] =
            WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        ticket.Properties.Items[AbsoluteExpiryProperty] =
            absolute.ToString("O", CultureInfo.InvariantCulture);
        var expiry = ClampAndValidateExpiry(ticket, absolute);
        var bytes = _protector.Protect(TicketSerializer.Default.Serialize(ticket));
        var key = BffDefaults.TicketCachePrefix +
            WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.foundation_bff_sessions
                (session_key, subject_id, ticket_ciphertext, created_utc, expires_utc, absolute_expires_utc)
            VALUES (@key, @subject, @ticket, @created, @expires, @absolute);
            """, connection);
        command.Parameters.Add("@key", NpgsqlDbType.Varchar, 80).Value = key;
        command.Parameters.Add("@subject", NpgsqlDbType.Uuid).Value = subject;
        command.Parameters.Add("@ticket", NpgsqlDbType.Bytea).Value = bytes;
        command.Parameters.Add("@created", NpgsqlDbType.TimestampTz).Value = issued.UtcDateTime;
        command.Parameters.Add("@expires", NpgsqlDbType.TimestampTz).Value = expiry.UtcDateTime;
        command.Parameters.Add("@absolute", NpgsqlDbType.TimestampTz).Value = absolute.UtcDateTime;
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, cancellationToken);
        return key;
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
        => RenewAsync(key, ticket, CancellationToken.None);

    public async Task RenewAsync(
        string key, AuthenticationTicket ticket, CancellationToken cancellationToken)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(ticket);
        var subject = ReadSubject(ticket);
        if (!TryGetAbsoluteExpiry(ticket, out var absolute))
            throw new InvalidOperationException(
                "BFF renewal requires the original protected absolute expiry.");
        if (absolute <= DateTimeOffset.UtcNow)
            return;

        var expiry = ClampAndValidateExpiry(ticket, absolute);
        var bytes = _protector.Protect(TicketSerializer.Default.Serialize(ticket));

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        // Acquire the row before examining its expiry. A lock-only competing
        // transaction may otherwise delay a previously evaluated time predicate.
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        await using (var rowLock = new NpgsqlCommand("""
            SELECT 1 FROM public.foundation_bff_sessions
            WHERE session_key = @key FOR UPDATE;
            """, connection, transaction))
        {
            rowLock.Parameters.Add("@key", NpgsqlDbType.Varchar, 80).Value = key;
            await SourceOwnedSqlTrace.ExecuteScalarAsync(rowLock, cancellationToken);
        }
        await using var command = new NpgsqlCommand("""
            UPDATE public.foundation_bff_sessions
            SET ticket_ciphertext = @ticket, expires_utc = @expires,
                revision = revision + 1
            WHERE session_key = @key
                AND revoked_utc IS NULL
                AND ticket_ciphertext IS NOT NULL
                AND expires_utc > clock_timestamp()
                AND absolute_expires_utc > clock_timestamp()
                AND absolute_expires_utc = @absolute
                AND subject_id = @subject;
            """, connection, transaction);
        command.Parameters.Add("@key", NpgsqlDbType.Varchar, 80).Value = key;
        command.Parameters.Add("@ticket", NpgsqlDbType.Bytea).Value = bytes;
        command.Parameters.Add("@expires", NpgsqlDbType.TimestampTz).Value = expiry.UtcDateTime;
        command.Parameters.Add("@absolute", NpgsqlDbType.TimestampTz).Value = absolute.UtcDateTime;
        command.Parameters.Add("@subject", NpgsqlDbType.Uuid).Value = subject;
        // No matching row is a normal stale renewal: NEVER insert it again.
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key)
        => RetrieveAsync(key, CancellationToken.None);

    public async Task<AuthenticationTicket?> RetrieveAsync(
        string key, CancellationToken cancellationToken)
    {
        if (!IsValidKey(key))
            return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT ticket_ciphertext, expires_utc, absolute_expires_utc, subject_id
            FROM public.foundation_bff_sessions
            WHERE session_key = @key
                AND revoked_utc IS NULL
                AND ticket_ciphertext IS NOT NULL
                AND expires_utc > clock_timestamp()
                AND absolute_expires_utc > clock_timestamp();
            """, connection);
        command.Parameters.Add("@key", NpgsqlDbType.Varchar, 80).Value = key;
        await using var reader = await SourceOwnedSqlTrace.ExecuteReaderAsync(
            command, CommandBehavior.SingleRow, cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var bytes = (byte[])reader[0];
        var dbExpiry = reader.GetDateTime(1);
        var dbAbsolute = reader.GetDateTime(2);
        if (reader.IsDBNull(3))
            return null;
        var dbSubject = reader.GetGuid(3);
        try
        {
            var ticket = TicketSerializer.Default.Deserialize(_protector.Unprotect(bytes));
            if (ticket is null ||
                !TryGetAbsoluteExpiry(ticket, out var ticketAbsolute) ||
                ticket.Properties.ExpiresUtc is not { } ticketExpiry ||
                ticketExpiry.UtcDateTime != dbExpiry ||
                ticketAbsolute.UtcDateTime != dbAbsolute ||
                !Guid.TryParse(ticket.Principal.FindFirst("sub")?.Value,
                    out var ticketSubject) || ticketSubject != dbSubject ||
                ticketExpiry <= DateTimeOffset.UtcNow ||
                ticketAbsolute <= DateTimeOffset.UtcNow ||
                ticketExpiry > ticketAbsolute)
                return null;
            return ticket;
        }
        catch (CryptographicException)
        {
            // A foreign/missing Data Protection key cannot grant a session.
            return null;
        }
    }

    public Task RemoveAsync(string key)
        => RemoveAsync(key, CancellationToken.None);

    public async Task RemoveAsync(string key, CancellationToken cancellationToken)
    {
        if (!IsValidKey(key))
            return;

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE public.foundation_bff_sessions
            SET revoked_utc = clock_timestamp(),
                ticket_ciphertext = NULL,
                revision = revision + 1
            WHERE session_key = @key AND revoked_utc IS NULL;
            """, connection);
        command.Parameters.Add("@key", NpgsqlDbType.Varchar, 80).Value = key;
        // Successful ExecuteNonQuery is a committed revocation. On DB outage
        // this throws and cannot falsely report successful logout.
        await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, cancellationToken);
    }

    /// <summary>
    /// Revokes all currently committed browser tickets belonging to the
    /// authenticated OIDC subject. No subject ID comes from a client payload.
    /// This does NOT prevent a later new OIDC sign-in, rotate refresh tokens,
    /// or terminate the upstream OpenIddict login session.
    /// </summary>
    public async Task<int> RevokeAllAsync(
        Guid subjectId, CancellationToken cancellationToken = default)
    {
        if (subjectId == Guid.Empty)
            throw new ArgumentException("A valid authenticated subject is required.",
                nameof(subjectId));

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE public.foundation_bff_sessions
            SET revoked_utc = clock_timestamp(),
                ticket_ciphertext = NULL,
                revision = revision + 1
            WHERE subject_id = @subject AND revoked_utc IS NULL;
            """, connection);
        command.Parameters.Add("@subject", NpgsqlDbType.Uuid).Value = subjectId;
        return await SourceOwnedSqlTrace.ExecuteNonQueryAsync(command, cancellationToken);
    }

    private static Guid ReadSubject(AuthenticationTicket ticket)
    {
        if (!Guid.TryParse(ticket.Principal.FindFirst("sub")?.Value, out var subject) ||
            subject == Guid.Empty)
            throw new InvalidOperationException(
                "A BFF PostgreSQL ticket requires an authenticated OIDC GUID subject.");
        return subject;
    }

    private static DateTimeOffset ClampAndValidateExpiry(
        AuthenticationTicket ticket, DateTimeOffset absolute)
    {
        var now = DateTimeOffset.UtcNow;
        var expiry = ticket.Properties.ExpiresUtc ??
            throw new InvalidOperationException("BFF tickets require an ExpiresUtc value.");
        if (absolute <= now || expiry <= now)
            throw new InvalidOperationException("Cannot persist an expired BFF session ticket.");
        if (expiry > absolute)
        {
            expiry = absolute;
            ticket.Properties.ExpiresUtc = expiry;
        }
        return expiry;
    }

    private static bool TryGetAbsoluteExpiry(
        AuthenticationTicket ticket, out DateTimeOffset absolute)
    {
        absolute = default;
        return ticket.Properties.Items.TryGetValue(AbsoluteExpiryProperty, out var value) &&
            DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out absolute);
    }

    private static bool IsValidKey(string? key)
        => !string.IsNullOrWhiteSpace(key) &&
            key.StartsWith(BffDefaults.TicketCachePrefix, StringComparison.Ordinal) &&
            key.Length == BffDefaults.TicketCachePrefix.Length + 43 &&
            key.AsSpan(BffDefaults.TicketCachePrefix.Length).IndexOfAnyExcept(
                "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_") < 0;

    private static void ValidateKey(string key)
    {
        if (!IsValidKey(key))
            throw new ArgumentException("Invalid BFF session key.", nameof(key));
    }
}

/// <summary>Verify the predeployed schema; runtime startup never performs DDL.</summary>
public sealed class PostgreSqlBffSchemaStartupGuard(string connectionString) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await BffStorageSchema.VerifyAsync(connection, DatabaseProvider.PostgreSql, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
