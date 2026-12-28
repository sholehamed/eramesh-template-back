using Infrastructure.Shared.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Modules.System.Identity.Domain.Entities;

namespace Modules.System.Identity.Infrastructure.Persistence.Configurations;

internal sealed class BranchMembershipConfiguration : AuditEntityConfiguration<BranchMembership>
{
    public override void Configure(EntityTypeBuilder<BranchMembership> builder)
    {
        base.Configure(builder);
        builder.ToTable("BranchMemberships");
        builder.HasIndex(x => new { x.TenantId, x.UserId, x.BranchId }).IsUnique();
        builder.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(x => x.Branch).WithMany().HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Restrict);
    }
}
