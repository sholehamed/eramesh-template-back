using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Infrastructure.Persistence;

namespace Modules.System.Identity.Application.Features.Tenants.Commands
{
    public record TenantDeleteCommand(Guid Id) : ICommand;
    public class TenantDeleteCommandHandler(IIdentityDbContext context) : ICommandHandler<TenantDeleteCommand>
    {
        public async Task Handle(TenantDeleteCommand command, CancellationToken cancellationToken)
        {
            if (command.Id == DefaultSeedData.MasterTenantId)
                throw new UnauthorizedAccessException("The installation tenant is managed by bootstrap configuration.");
            Tenant? entity = await context.Tenants.FirstOrDefaultAsync(x => x.Id == command.Id, cancellationToken);
            Guard.Against.NotFound(command.Id, entity);
            context.Tenants.Remove(entity);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
