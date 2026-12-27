using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;

namespace Modules.System.Identity.Application.Features.Roles.Queries
{
    public class RolePermissionsTreeQuery : IQuery<RolePermissionTreeResponseDto>
    {
        public Guid RoleId { get; set; }
    }
    public sealed class RolePermissionTreeResponseDto
    {
        public List<ModulePermissionTreeDto> Modules { get; set; } = new();
        public List<PermissionTreeDto> UncategorizedPermissions { get; set; } = new();
        public List<Guid> SelectedPermissionIds { get; set; } = new();
    }

    public sealed class ModulePermissionTreeDto
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = default!;
        public string Title { get; set; } = default!;
        public string? Description { get; set; }
        public int SortOrder { get; set; }
        public bool IsActive { get; set; }

        public List<ResourcePermissionTreeDto> Resources { get; set; } = new();
    }

    public sealed class ResourcePermissionTreeDto
    {
        public Guid Id { get; set; }
        public Guid ModuleId { get; set; }
        public string Code { get; set; } = default!;
        public string Title { get; set; } = default!;
        public string? Description { get; set; }
        public int SortOrder { get; set; }
        public bool IsActive { get; set; }

        public List<PermissionTreeDto> Permissions { get; set; } = new();
    }

    public sealed class PermissionTreeDto
    {
        public Guid Id { get; set; }
        public Guid? ResourceId { get; set; }
        public string Code { get; set; } = default!;
        public string Name { get; set; } = default!;
        public string? Description { get; set; }
        public bool IsActive { get; set; }
    }
    public class RolePermissionTreeQueryHandler : IQueryHandler<RolePermissionsTreeQuery, RolePermissionTreeResponseDto>
    {
        private readonly IIdentityDbContext _context;

        public RolePermissionTreeQueryHandler(IIdentityDbContext context)
        {
            _context = context;
        }

       public async Task<RolePermissionTreeResponseDto> Handle(RolePermissionsTreeQuery request, CancellationToken cancellationToken)
        {
            var master = global::Modules.System.Identity.Infrastructure.Persistence.DefaultSeedData.MasterTenant.Id;
            if (!await _context.Roles.IgnoreQueryFilters(["tenant"]).AsNoTracking()
                .AnyAsync(x => x.Id == request.RoleId && x.TenantId == master &&
                    x.Scope == global::Modules.System.Identity.Domain.Entities.RoleScope.System &&
                    x.NormalizedName != "SUPERADMIN", cancellationToken))
                throw new UnauthorizedAccessException("Role is outside the editable System scope.");

            var selectedPermissionIds = await _context.RolePermissions
             .IgnoreQueryFilters(["tenant"]).AsNoTracking()
             .Where(x => x.RoleId == request.RoleId && x.TenantId == master && x.Role!.TenantId == master)
             .Select(x => x.PermissionId)
             .ToListAsync(cancellationToken);

            var modules = await _context.Modules
                .AsNoTracking()
                .Where(module => module.IsActive)
                .OrderBy(module => module.SortOrder)
                .ThenBy(module => module.Title)
                .Select(module => new ModulePermissionTreeDto
                {
                    Id = module.Id,
                    Code = module.Code,
                    Title = module.Title,
                    Description = module.Description,
                    SortOrder = module.SortOrder,
                    IsActive = module.IsActive,

                    Resources = module.Resources!
                        .Where(resource => resource.IsActive)
                        .OrderBy(resource => resource.SortOrder)
                        .ThenBy(resource => resource.Title)
                        .Select(resource => new ResourcePermissionTreeDto
                        {
                            Id = resource.Id,
                            ModuleId = resource.ModuleId,
                            Code = resource.Code,
                            Title = resource.Title,
                            Description = resource.Description,
                            SortOrder = resource.SortOrder,
                            IsActive = resource.IsActive,

                            Permissions = resource.Permissions!
                                .Where(permission => permission.IsActive)
                                .OrderBy(permission => permission.Code)
                                .Select(permission => new PermissionTreeDto
                                {
                                    Id = permission.Id,
                                    ResourceId = permission.ResourceId,
                                    Code = permission.Code,
                                    Name = permission.Name,
                                    Description = permission.Description,
                                    IsActive = permission.IsActive
                                })
                                .ToList()
                        })
                        .ToList()
                })
                .ToListAsync(cancellationToken);

            // Include every active permission the existing writer can accept, even
            // when its resource/module is missing or inactive. Never silently omit a grant.
            var categorizedIds = modules.SelectMany(m => m.Resources)
                .SelectMany(r => r.Permissions).Select(p => p.Id).ToHashSet();
            var activePermissions = await _context.Permissions.AsNoTracking()
                .Where(p => p.IsActive).OrderBy(p => p.Code).ThenBy(p => p.Id)
                .Select(p => new PermissionTreeDto
                {
                    Id = p.Id, ResourceId = p.ResourceId, Code = p.Code,
                    Name = p.Name, Description = p.Description, IsActive = p.IsActive
                }).ToListAsync(cancellationToken);

            return new RolePermissionTreeResponseDto
            {
                Modules = modules,
                UncategorizedPermissions = activePermissions.Where(p => !categorizedIds.Contains(p.Id)).ToList(),
                SelectedPermissionIds = selectedPermissionIds
            };
        }
    }
}
