using Domain.Shared.Entities;
using Modules.System.FileStorage.Domain.Common;

namespace Modules.System.FileStorage.Domain.Entities
{
    public class Media : Entity
    {
        public MediaOwnerKind OwnerKind { get; private set; }
        public Guid? OwnerUserId { get; private set; }
        public Guid? OwnerTenantId { get; private set; }
        public MediaPurpose Purpose { get; private set; }
        // Null means retain. A later trusted, terminal release protocol may set
        // this only after proving the ID can no longer be bound by Identity.
        public DateTime? AvatarReleasedAtUtc { get; private set; }

        public string OriginalFileName { get; private set; } = default!;
        public string ContentType { get; private set; } = default!;
        public long FileSize { get; private set; }
        public MediaType MediaType { get; private set; }
        public MediaProcessingStatus ProcessingStatus { get; private set; }
        public int? Width { get; private set; }
        public int? Height { get; private set; }
        public double? DurationSeconds { get; private set; }
        public DateTime CreatedAt { get; private set; }
        public DateTime? ProcessedAt { get; private set; }
        public string? ErrorMessage { get; private set; }

        public virtual ICollection<MediaBinary> Binaries {  get; private set; }=new List<MediaBinary>();

        private Media() { }

        public Media(Guid id) : base(id)
        {
        }

        public static Media Create(
            Guid id,
            string originalFileName,
            string contentType,
            long fileSize,
            MediaType mediaType)
        {
            return new Media(id)
            {
                OriginalFileName = originalFileName,
                ContentType = contentType,
                FileSize = fileSize,
                MediaType = mediaType,
                ProcessingStatus = MediaProcessingStatus.Pending,
                CreatedAt = DateTime.UtcNow
            };
        }

        /// <summary>
        /// Only a server-resolved actor/scope may be passed here; never bind
        /// these values from a request DTO. Create is retained for legacy records
        /// during the staged migration; the HTTP ownership cutover is separate.
        /// </summary>
        public static Media CreateOwned(
            Guid id, string originalFileName, string contentType,
            long fileSize, MediaType mediaType, Guid ownerUserId, Guid? ownerTenantId)
        {
            if (ownerUserId == Guid.Empty || ownerTenantId == Guid.Empty)
                throw new ArgumentException("A valid media owner is required.");

            var media = Create(id, originalFileName, contentType, fileSize, mediaType);
            media.OwnerKind = ownerTenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser;
            media.OwnerUserId = ownerUserId;
            media.OwnerTenantId = ownerTenantId;
            return media;
        }

        /// <summary>New dedicated avatar, never inferred from a historical name or owner.</summary>
        public static Media CreateProfileAvatar(Guid id, string originalFileName, string contentType,
            long fileSize, Guid ownerUserId, Guid ownerTenantId)
        {
            var media = CreateOwned(id, originalFileName, contentType, fileSize,
                MediaType.Image, ownerUserId, ownerTenantId);
            media.Purpose = MediaPurpose.ProfileAvatar;
            return media;
        }

        public static Media CreateTenantBrand(Guid id, Guid tenantId, MediaPurpose purpose, byte[] bytes, int width, int height)
        {
            if (tenantId == Guid.Empty || purpose is not (MediaPurpose.TenantLogo or MediaPurpose.TenantFavicon))
                throw new ArgumentException("Invalid tenant brand slot.");
            var name = purpose == MediaPurpose.TenantLogo ? "logo.webp" : "favicon.webp";
            var media = Create(id, name, "image/webp", bytes.LongLength, MediaType.Image);
            media.OwnerKind = MediaOwnerKind.TenantBrand;
            media.OwnerTenantId = tenantId;
            media.Purpose = purpose;
            media.AddBinary(MediaBinary.Create(Guid.NewGuid(), id, MediaVariantType.Optimized,
                name, "image/webp", ".webp", bytes));
            media.MarkReady(width, height, null);
            return media;
        }

        public bool IsOwnedBy(Guid userId, Guid? tenantId) =>
            userId != Guid.Empty && tenantId != Guid.Empty &&
            OwnerKind == (tenantId is null ? MediaOwnerKind.SystemUser : MediaOwnerKind.TenantUser) &&
            OwnerUserId == userId &&
            OwnerTenantId == tenantId;

        public void MarkProcessing()
        {
            ProcessingStatus = MediaProcessingStatus.Processing;
            ErrorMessage = null;
        }

        public void MarkReady(int? width, int? height, double? durationSeconds)
        {
            Width = width;
            Height = height;
            DurationSeconds = durationSeconds;
            ProcessingStatus = MediaProcessingStatus.Ready;
            ProcessedAt = DateTime.UtcNow;
            ErrorMessage = null;
        }

        public void MarkFailed(string? errorMessage)
        {
            ProcessingStatus = MediaProcessingStatus.Failed;
            ErrorMessage = errorMessage;
        }

        public void AddBinary(MediaBinary binary)
        {
            Binaries.Add(binary);
        }
    }
}