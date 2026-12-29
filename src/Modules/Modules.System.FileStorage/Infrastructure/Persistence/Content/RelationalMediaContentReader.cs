using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using System.Data;
using System.Data.Common;
using Npgsql;

using Modules.System.FileStorage.Infrastructure.Persistence.Repositories;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Content
{
    // The byte reader owns the scope predicate and the stream's independent connection.
    // Future storage implementations must preserve the same fail-closed contract.
    internal interface IMediaContentReader
    {
        Task<MediaDownloadResult?> OpenDownloadStreamAsync(Guid mediaId, MediaVariantType variantType,
            MediaOwnerScope owner, CancellationToken cancellationToken = default);
    }

    internal sealed class RelationalMediaContentReader(AppDbContext context) : IMediaContentReader
    {
        public Task<MediaDownloadResult?> OpenDownloadStreamAsync(
            Guid mediaId, MediaVariantType variantType, MediaOwnerScope owner,
            CancellationToken cancellationToken = default) =>
            OpenCoreAsync(mediaId, variantType, owner, null, null, cancellationToken);

        // Route selection is provider-neutral; recheck the selected relational
        // row by ID, never silently serve a different duplicate variant.
        internal Task<MediaDownloadResult?> OpenSelectedRelationalAsync(Guid mediaId, MediaVariantType variantType,
            MediaOwnerScope owner, Guid binaryId, CancellationToken cancellationToken) =>
            OpenCoreAsync(mediaId, variantType, owner, binaryId, null, cancellationToken);

        // A reservation must open the exact binary ID, never the first matching variant.
        internal Task<MediaDownloadResult?> OpenReservedSourceAsync(MediaObjectWriteIntent intent,
            CancellationToken cancellationToken = default) =>
            OpenCoreAsync(intent.MediaId, intent.VariantType,
                new MediaOwnerScope(intent.OwnerUserId, intent.OwnerTenantId), intent.Id, intent, cancellationToken);

        private async Task<MediaDownloadResult?> OpenCoreAsync(Guid mediaId, MediaVariantType variantType,
            MediaOwnerScope owner, Guid? selectedId, MediaObjectWriteIntent? intent, CancellationToken cancellationToken)
        {
            if (mediaId == Guid.Empty || owner.UserId == Guid.Empty || owner.TenantId == Guid.Empty)
                return null;

            cancellationToken.ThrowIfCancellationRequested();

            // The context's actual provider is authoritative. A new connection
            // belongs to the stream; the scoped EF context keeps its own connection.
            var connectionString = context.Database.GetConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("Database connection string not found.");

            var contextConnection = context.Database.GetDbConnection();
            DbConnection connection = contextConnection switch
            {
                SqlConnection => new SqlConnection(connectionString),
                NpgsqlConnection => new NpgsqlConnection(connectionString),
                _ => throw new InvalidOperationException("Unsupported media database provider.")
            };
            DbCommand? command = null;
            DbDataReader? reader = null;
            var transferred = false;
            try
            {
                await connection.OpenAsync(cancellationToken);
                command = connection.CreateCommand();
                // Ownership is also checked atomically in the byte query, so
                // a caller cannot bypass scope by using this repository directly.
                command.CommandText = contextConnection is NpgsqlConnection
                    ? """
                    SELECT b."FileName", b."ContentType", b."FileSize", b."Data"
                    FROM "MediaBinary" b JOIN "Media" m ON b."MediaId" = m."Id"
                    WHERE b."MediaId" = @MediaId AND b."VariantType" = @VariantType
                      AND m."OwnerKind" = @OwnerKind AND m."OwnerUserId" = @OwnerUserId
                      AND m."AvatarReleasedAtUtc" IS NULL
                      AND b."StorageProvider" = 0 AND b."StorageLocator" IS NULL
                      AND (@SelectedId IS NULL OR b."Id" = @SelectedId)
                      AND (@BinaryId IS NULL OR (b."Id" = @BinaryId AND b."FileSize" = @ContentLength
                           AND b."ContentSha256" = @ContentSha256 AND m."ProcessingStatus" = @Ready))
                      AND (m."OwnerTenantId" = @OwnerTenantId OR (m."OwnerTenantId" IS NULL AND @OwnerTenantId IS NULL))
                    ORDER BY b."Id" LIMIT 1
                    """
                    : """
                    SELECT TOP(1) b.FileName, b.ContentType, b.FileSize, b.Data
                    FROM MediaBinary b JOIN Media m ON b.MediaId = m.Id
                    WHERE b.MediaId = @MediaId AND b.VariantType = @VariantType
                      AND m.OwnerKind = @OwnerKind AND m.OwnerUserId = @OwnerUserId
                      AND m.AvatarReleasedAtUtc IS NULL
                      AND b.StorageProvider = 0 AND b.StorageLocator IS NULL
                      AND (@SelectedId IS NULL OR b.Id = @SelectedId)
                      AND (@BinaryId IS NULL OR (b.Id = @BinaryId AND b.FileSize = @ContentLength
                           AND b.ContentSha256 = @ContentSha256 AND m.ProcessingStatus = @Ready))
                      AND (m.OwnerTenantId = @OwnerTenantId OR (m.OwnerTenantId IS NULL AND @OwnerTenantId IS NULL))
                    ORDER BY b.Id
                    """;
                AddParameter(command, "@MediaId", DbType.Guid, mediaId);
                AddParameter(command, "@VariantType", DbType.Int32, (int)variantType);
                AddParameter(command, "@OwnerKind", DbType.Int32,
                    (int)(owner.TenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser));
                AddParameter(command, "@OwnerUserId", DbType.Guid, owner.UserId);
                AddParameter(command, "@OwnerTenantId", DbType.Guid, (object?)owner.TenantId ?? DBNull.Value);

                AddParameter(command, "@SelectedId", DbType.Guid, (object?)selectedId ?? DBNull.Value);
                AddParameter(command, "@BinaryId", DbType.Guid, (object?)intent?.Id ?? DBNull.Value);
                AddParameter(command, "@ContentLength", DbType.Int64, (object?)intent?.ContentLength ?? DBNull.Value);
                AddParameter(command, "@ContentSha256", DbType.String, (object?)intent?.ContentSha256 ?? DBNull.Value);
                AddParameter(command, "@Ready", DbType.Int32, (int)MediaProcessingStatus.Ready);

                reader = await command.ExecuteReaderAsync(
                    CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    return null;

                var fileName = reader.IsDBNull(0) ? "file.bin" : reader.GetString(0);
                var contentType = reader.IsDBNull(1) ? "application/octet-stream" : reader.GetString(1);
                var fileSize = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
                var stream = reader.GetStream(3);
                var result = new MediaDownloadResult
                {
                    FileName = fileName,
                    ContentType = contentType,
                    ContentLength = fileSize,
                    Content = new DbDataReaderStream(stream, reader, command, connection)
                };
                transferred = true;
                return result;
            }
            finally
            {
                if (!transferred)
                {
                    try { if (reader is not null) await reader.DisposeAsync(); }
                    finally
                    {
                        try { if (command is not null) await command.DisposeAsync(); }
                        finally { await connection.DisposeAsync(); }
                    }
                }
            }
        }

        private static void AddParameter(DbCommand command, string name, DbType type, object value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = type;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }
}
