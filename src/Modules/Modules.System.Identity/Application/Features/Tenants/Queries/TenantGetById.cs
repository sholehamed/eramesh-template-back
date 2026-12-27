using Application.Shared.Abstractions.Mapping;
using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;

namespace Modules.System.Identity.Application.Features.Tenants.Queries
{
    public record TenantGetByIdQuery(Guid Id) : IQuery<TenantGetByIdDto>
    {
    }

    public record TenantGetByIdDto : MapFrom<Tenant>
    {
        public Guid Id { get; set; }
        public string Name { get; init; }
        public string? Domain { get; set; }
        public Guid? Logo { get; set; }
        public Guid? Favicon { get; set; }
        public string Slug { get; init; }
        public bool IsActive { get; init; }
        public bool IsMaster { get; init; }

        public override void Mapping(Profile profile)
        {
            var masterId = DefaultSeedData.MasterTenantId;
            profile.CreateMap<Tenant, TenantGetByIdDto>()
                .ForMember(x => x.IsMaster, opt => opt.MapFrom(x => x.Id == masterId));
        }

    }
    public class TenantGetByIdQueryHandler(IMapper mapper, IIdentityDbContext context) : IQueryHandler<TenantGetByIdQuery, TenantGetByIdDto>
    {
        public async Task<TenantGetByIdDto> Handle(TenantGetByIdQuery request, CancellationToken cancellationToken)
        {

            var res = await context.Tenants.AsNoTracking()
                .Where(x => x.Id == request.Id)
                .ProjectTo<TenantGetByIdDto>(mapper.ConfigurationProvider).FirstOrDefaultAsync(cancellationToken) ?? throw new KeyNotFoundException();
            return res;
        }
    }
}

