using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Application.Features.Menus;

namespace Modules.System.Identity.Application.Features.Menus.Commands
{
    public sealed class MenuHasChildrenException() : Exception("Delete child menus first.") { }
    public record MenuDeleteCommand(Guid Id, string? ExpectedVersion = null) : ICommand
    {
    }
    public class MenuDeleteCommandHandler(IIdentityDbContext context) : ICommandHandler<MenuDeleteCommand>
    {
        public async Task Handle(MenuDeleteCommand command, CancellationToken cancellationToken)
        {
            Menu? entity = await context.Menus.FirstOrDefaultAsync(x => x.Id == command.Id, cancellationToken);
            Guard.Against.NotFound(command.Id, entity);
            MenuWriteVersion.Check(entity.RowVersion, command.ExpectedVersion);
            if (await context.Menus.AnyAsync(x => x.ParentId == command.Id, cancellationToken))
                throw new MenuHasChildrenException();
            context.Menus.Remove(entity);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
