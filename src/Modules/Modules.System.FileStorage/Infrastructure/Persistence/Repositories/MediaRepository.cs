using Microsoft.EntityFrameworkCore;
using Modules.System.FileStorage.Application.Abstraction.Interfaces;
using Modules.System.FileStorage.Domain.Common;
using Modules.System.FileStorage.Domain.Entities;
using Modules.System.FileStorage.Infrastructure.Persistence.Contexts;
using Modules.System.FileStorage.Infrastructure.Persistence.Content;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Repositories
{
    public class MediaRepository : IMediaRepository
    {
        private readonly AppDbContext _context;

        private readonly IMediaContentReader _contentReader;

        public MediaRepository(AppDbContext context) : this(context, new ProviderMediaContentReader(context, () =>
            throw new InvalidOperationException("Private object storage is not configured.")))
        {
        }

        internal MediaRepository(AppDbContext context, IMediaContentReader contentReader)
        {
            _context = context;
            _contentReader = contentReader;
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
        public Task<MediaDownloadResult?> OpenDownloadStreamAsync(
            Guid mediaId, MediaVariantType variantType, MediaOwnerScope owner,
            CancellationToken cancellationToken = default)
            => _contentReader.OpenDownloadStreamAsync(mediaId, variantType, owner, cancellationToken);
    }
}
