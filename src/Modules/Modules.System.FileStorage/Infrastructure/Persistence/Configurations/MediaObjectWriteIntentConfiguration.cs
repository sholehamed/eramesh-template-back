using Infrastructure.Shared.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Modules.System.FileStorage.Domain.Entities;

namespace Modules.System.FileStorage.Infrastructure.Persistence.Configurations;

internal sealed class MediaObjectWriteIntentConfiguration : EntityBaseConfiguration<MediaObjectWriteIntent>
{
    public override void Configure(EntityTypeBuilder<MediaObjectWriteIntent> builder)
    {
        builder.ToTable("MediaObjectWriteIntent");
        base.Configure(builder);
        // Id is exactly the source variant ID; never database-generated.
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.StorageLocator).HasMaxLength(512).IsRequired();
        builder.Property(x => x.DestinationFingerprint).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(x => x.ContentSha256).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.HasIndex(x => new { x.VerifiedAtUtc, x.CreatedAtUtc, x.Id });
        builder.HasIndex(x => new { x.DestinationFingerprint, x.CreatedAtUtc, x.Id });
        // No FK/cascade: a deleted source still requires reconciliation.
    }
}
