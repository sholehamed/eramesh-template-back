using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Application.Features.Menus;

namespace Modules.System.Identity.Application.Features.MenuCategories.Commands
{
    public sealed class MenuCategoryHasMenusException() : Exception("Delete all menus in this category first.") { }
    public record MenuCategoryDeleteCommand(Guid Id, string? ExpectedVersion = null) : ICommand
    {
    }
    public class MenuCategoryDeleteCommandHandler(IIdentityDbContext context) : ICommandHandler<MenuCategoryDeleteCommand>
    {
        public async Task Handle(MenuCategoryDeleteCommand command, CancellationToken cancellationToken)
        {
            MenuCategory? entity = await context.MenuCategories.FirstOrDefaultAsync(x => x.Id == command.Id, cancellationToken);
            Guard.Against.NotFound(command.Id, entity);
            MenuWriteVersion.Check(entity.RowVersion, command.ExpectedVersion);
            if (await context.Menus.AnyAsync(x => x.CategoryId == command.Id, cancellationToken))
                throw new MenuCategoryHasMenusException();
            context.MenuCategories.Remove(entity);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
