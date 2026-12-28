using System.Reflection;
using Domain.Shared.Common;
using Infrastructure.Shared.Persistence.Contexts;
using Microsoft.EntityFrameworkCore;
using Modules.System.Identity.Infrastructure.Persistence.Interceptors;
using Modules.System.Identity.Web.Util;

namespace Modules.System.Identity.Infrastructure.Persistence.Contexts;

/// <summary>
/// Product context integration of the verified branch scope. Tenant-wide
/// entities keep their own authorization rules. A context is operation-local;
/// it must never be pooled or reused with another scope.
/// </summary>
public abstract class OperationalBranchDbContext(
    DbContextOptions options, TenantOperationalBranchScope? scope) : BaseDbContext(options)
{
    public const string BranchFilterName = "operational-branch";

    // Instance accessors deliberately let EF parameterize its cached model.
    // Never capture the first context's tenant or branch in a local constant.
    private bool HasOperationalScope => scope is not null;
    private Guid OperationalTenantId => scope?.TenantId ?? Guid.Empty;
    private Guid OperationalBranchId => scope?.BranchId ?? Guid.Empty;

    protected sealed override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.AddInterceptors(new OperationalBranchSaveChangesInterceptor(scope));
    }

    protected sealed override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        ConfigureOperationalModel(builder);
        OperationalBranchSaveChangesInterceptor.ConfigureModel(builder);

        foreach (var type in builder.Model.GetEntityTypes().ToArray())
        {
            if (!typeof(IMustHaveBranch).IsAssignableFrom(type.ClrType)) continue;
            if (type.BaseType is not null)
            {
                var root = type;
                while (root.BaseType is { } parent) root = parent;
                if (!typeof(IMustHaveBranch).IsAssignableFrom(root.ClrType) ||
                    !typeof(IMustHaveTenant).IsAssignableFrom(root.ClrType))
                    throw new InvalidOperationException("Branch ownership must be mapped on the hierarchy root.");
                continue; // EF filters are defined on hierarchy roots only.
            }
            typeof(OperationalBranchDbContext)
                .GetMethod(nameof(ApplyBranchFilter), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(type.ClrType)
                .Invoke(this, [builder]);
        }
    }

    // Use the existing module configuration conventions here. Provider options
    // are supplied by the normal shared database registration at construction.
    protected abstract void ConfigureOperationalModel(ModelBuilder builder);

    private void ApplyBranchFilter<TEntity>(ModelBuilder builder)
        where TEntity : class, IMustHaveTenant, IMustHaveBranch
    {
        builder.Entity<TEntity>().HasQueryFilter(BranchFilterName, entity =>
            HasOperationalScope && entity.TenantId == OperationalTenantId &&
            entity.BranchId == OperationalBranchId);
    }
}
