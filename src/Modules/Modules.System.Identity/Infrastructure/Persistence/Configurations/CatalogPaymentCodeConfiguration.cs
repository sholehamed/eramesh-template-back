using Infrastructure.Shared.Persistence.Configurations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Modules.System.Identity.Domain.Entities;

namespace Modules.System.Identity.Infrastructure.Persistence.Configurations;

internal sealed class CatalogPaymentCodeConfiguration : AuditEntityConfiguration<CatalogPaymentCode>
{
    public override void Configure(EntityTypeBuilder<CatalogPaymentCode> b)
    {
        base.Configure(b);
        b.ToTable("CatalogPaymentCodes", t =>
        {
            t.HasCheckConstraint("CK_CatalogPaymentCodes_Currency",
                IdentityRelationalSql.For(b, "[Currency] = 'IRR'"));
            t.HasCheckConstraint("CK_CatalogPaymentCodes_Dates",
                IdentityRelationalSql.For(b, "[EndsAtUtc] > [StartsAtUtc]"));
            t.HasCheckConstraint("CK_CatalogPaymentCodes_Amount",
                IdentityRelationalSql.For(b, "[Amount] > 0"));
            t.HasCheckConstraint("CK_CatalogPaymentCodes_Redemption",
                IdentityRelationalSql.For(b, "([RedeemedOrderId] IS NULL AND [RedeemedAtUtc] IS NULL) OR ([RedeemedOrderId] IS NOT NULL AND [RedeemedAtUtc] IS NOT NULL)"));
        });
        b.Property(x => x.Title).HasMaxLength(120).IsRequired();
        b.Property(x => x.CodeHash).HasMaxLength(64).IsRequired();
        b.Property(x => x.Currency).HasMaxLength(3).IsRequired();
        b.Property(x => x.Amount).HasPrecision(19, 2);
        b.HasIndex(x => x.CodeHash).IsUnique();
        b.HasIndex(x => x.RedeemedOrderId).IsUnique()
            .HasFilter(IdentityRelationalSql.For(b, "[RedeemedOrderId] IS NOT NULL"));
        b.HasOne<TenantPlanOrder>().WithMany().HasForeignKey(x => x.RedeemedOrderId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
