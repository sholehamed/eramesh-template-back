using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using System.Data;
using System.Data.Common;
using Npgsql;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories
{
    public class MediaRepository : IMediaRepository
    {
        private readonly AppDbContext _context;

        public MediaRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task AddAsync(Media media, CancellationToken cancellationToken = default)
        {
            if (media.Purpose != MediaPurpose.General)
                throw new InvalidOperationException("Dedicated media requires its dedicated storage path.");
            await _context.Media.AddAsync(media, cancellationToken);
        }

        public Task<Media?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return _context.Media
                .Include(x => x.Binaries)
                .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        }

        // Metadata-only exact-owner predicate. No binary materialization and no
        // administrator, unassigned or cross-tenant fallback.
        public Task<bool> IsOwnedByAsync(Guid id, MediaOwnerScope owner,
            CancellationToken cancellationToken = default)
        {
            if (id == Guid.Empty || owner.UserId == Guid.Empty || owner.TenantId == Guid.Empty)
                return Task.FromResult(false);

            var kind = owner.TenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser;
            return _context.Media.AsNoTracking().AnyAsync(m =>
                m.Id == id && m.OwnerKind == kind &&
                m.OwnerUserId == owner.UserId && m.OwnerTenantId == owner.TenantId,
                cancellationToken);
        }

        public Task<MediaBinary?> GetBinaryAsync(Guid mediaId, MediaVariantType variantType, CancellationToken cancellationToken = default)
        {
            return _context.MediaBinaries
                .FirstOrDefaultAsync(x => x.MediaId == mediaId && x.VariantType == variantType, cancellationToken);
        }

        public async Task AddBinaryAsync(MediaBinary binary, CancellationToken cancellationToken = default)
        {
            await _context.MediaBinaries.AddAsync(binary, cancellationToken);
        }

        public async Task DeleteVariantsAsync(Guid mediaId, params MediaVariantType[] variants)
        {
            var binaries = await _context.MediaBinaries
                .Where(x => x.MediaId == mediaId && variants.Contains(x.VariantType))
                .ToListAsync();

            _context.MediaBinaries.RemoveRange(binaries);
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            return _context.SaveChangesAsync(cancellationToken);
        }
        public async Task<MediaDownloadResult?> OpenDownloadStreamAsync(
            Guid mediaId, MediaVariantType variantType, MediaOwnerScope owner,
            CancellationToken cancellationToken = default)
        {
            if (mediaId == Guid.Empty || owner.UserId == Guid.Empty || owner.TenantId == Guid.Empty)
                return null;

            // The context's actual provider is authoritative. A new connection
            // belongs to the stream; the scoped EF context keeps its own connection.
            var connectionString = _context.Database.GetConnectionString();
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException("Database connection string not found.");

            var contextConnection = _context.Database.GetDbConnection();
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
                      AND (m."OwnerTenantId" = @OwnerTenantId OR (m."OwnerTenantId" IS NULL AND @OwnerTenantId IS NULL))
                    ORDER BY b."Id" LIMIT 1
                    """
                    : """
                    SELECT TOP(1) b.FileName, b.ContentType, b.FileSize, b.Data
                    FROM MediaBinary b JOIN Media m ON b.MediaId = m.Id
                    WHERE b.MediaId = @MediaId AND b.VariantType = @VariantType
                      AND m.OwnerKind = @OwnerKind AND m.OwnerUserId = @OwnerUserId
                      AND m.AvatarReleasedAtUtc IS NULL
                      AND (m.OwnerTenantId = @OwnerTenantId OR (m.OwnerTenantId IS NULL AND @OwnerTenantId IS NULL))
                    ORDER BY b.Id
                    """;
                AddParameter(command, "@MediaId", DbType.Guid, mediaId);
                AddParameter(command, "@VariantType", DbType.Int32, (int)variantType);
                AddParameter(command, "@OwnerKind", DbType.Int32,
                    (int)(owner.TenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser));
                AddParameter(command, "@OwnerUserId", DbType.Guid, owner.UserId);
                AddParameter(command, "@OwnerTenantId", DbType.Guid, (object?)owner.TenantId ?? DBNull.Value);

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
