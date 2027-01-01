namespace Modules.System.FileStorage.Domain.Common
{
    // Unassigned is reserved for historical data whose ownership is unknown.
    public enum MediaOwnerKind
    {
        Unassigned = 0,
        SystemUser = 1,
        TenantUser = 2,
        TenantBrand = 3
    }

    // Only the dedicated, server-owned avatar preparation path assigns ProfileAvatar.
    public enum MediaPurpose
    {
        General = 0,
        ProfileAvatar = 1,
        TenantLogo = 2,
        TenantFavicon = 3
    }

    public enum MediaType
    {
        Image = 1,
        Video = 2,
        File = 3
    }
    public enum MediaProcessingStatus
    {
        Pending = 0,
        Processing = 1,
        Ready = 2,
        Failed = 3
    }
    // Persisted per variant. ObjectStorage is reserved until the mixed-mode
    // lifecycle is implemented and its database constraint explicitly upgraded.
    public enum MediaStorageProvider
    {
        Relational = 0,
        ObjectStorage = 1
    }

    public enum MediaVariantType
    {
        Original = 1,
        Optimized = 2,
        Thumbnail = 3
    }
}
