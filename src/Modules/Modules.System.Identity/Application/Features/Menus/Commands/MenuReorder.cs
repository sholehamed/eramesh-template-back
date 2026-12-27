using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;

namespace Modules.System.Identity.Application.Features.Menus.Commands
{
    public record MenuReorderCommand:ICommand
    {
        public Guid CategoryId { get; init; }
        public List<MenuOrderItemDto> Items { get; init; } = new();
    }
    public record MenuOrderItemDto
    {
        public Guid Id { get; init; }
        public Guid? ParentId { get; init; }
        public short Order { get; init; }
        public string? ExpectedVersion { get; init; }
    }
    public class MenuReorderCommandHandler : ICommandHandler<MenuReorderCommand>
    {
        private readonly IIdentityDbContext _context;

        public MenuReorderCommandHandler(IIdentityDbContext context)
        {
            _context = context;
        }

        public async Task Handle(MenuReorderCommand command, CancellationToken ct)
        {
            var menus = await _context.Menus
                   .Where(x => x.CategoryId == command.CategoryId)
                   .ToListAsync(ct);

            if (command.CategoryId == Guid.Empty || command.Items is null ||
                command.Items.Count == 0 || command.Items.Any(x => x is null || x.Id == Guid.Empty || x.Order < 0) ||
                command.Items.Select(x => x.Id).Distinct().Count() != command.Items.Count)
                throw new FluentValidation.ValidationException("Invalid menu reorder request.");

            var byId = menus.ToDictionary(x => x.Id);
            // Reorder only changes sibling order. Validate the entire batch before
            // tracking any changes: a forged parent/id must not partially apply.
            foreach (var item in command.Items)
            {
                if (!byId.TryGetValue(item.Id, out var menu) || menu.ParentId != item.ParentId)
                    throw new FluentValidation.ValidationException("Reorder cannot move a menu between parents or categories.");
                MenuWriteVersion.Check(menu.RowVersion, item.ExpectedVersion);
            }

            foreach (var item in command.Items)
                byId[item.Id].Order = item.Order;

            await _context.SaveChangesAsync(ct);
        }
    }
}
