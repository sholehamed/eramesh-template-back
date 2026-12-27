using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Application.Features.Menus;

namespace Modules.System.Identity.Application.Features.Menus.Commands;

public record MenuUpdateCommand : ICommand
{
    public Guid Id { get; set; }
    public string? ExpectedVersion { get; set; }
    public Guid CategoryId { get; set; }
    public Guid? ParentId { get; set; }
    public bool IsActive { get; set; }
    public bool IsHidden { get; set; }
    public required string Title { get; set; }
    public string? Icon { get; set; }
    public short Order { get; set; }
    public string? Route { get; set; }
    public string? ExternalUrl { get; set; }
    public Guid? PermissionId { get; set; }
}

public sealed class MenuUpdateCommandValidator : AbstractValidator<MenuUpdateCommand>
{
    public MenuUpdateCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.CategoryId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Order).GreaterThanOrEqualTo((short)0);
        RuleFor(x => x.Icon).MaximumLength(50);
        RuleFor(x => x).Must(x =>
                string.IsNullOrWhiteSpace(x.Route) || string.IsNullOrWhiteSpace(x.ExternalUrl))
            .WithMessage("A menu cannot have both a route and an external URL.");
        RuleFor(x => x).Must(x => x.ParentId != x.Id)
            .WithMessage("A menu cannot be its own parent.");
    }
}

public sealed class MenuUpdateCommandHandler(IIdentityDbContext context)
    : ICommandHandler<MenuUpdateCommand>
{
    public async Task Handle(MenuUpdateCommand command, CancellationToken cancellationToken)
    {
        // Never load Users by the Menu ID. Update exactly the requested Menu entity.
        var menu = await context.Menus
            .FirstOrDefaultAsync(x => x.Id == command.Id, cancellationToken);
        Guard.Against.NotFound(command.Id, menu);
        MenuWriteVersion.Check(menu.RowVersion, command.ExpectedVersion);

        if (menu.CategoryId != command.CategoryId)
            throw new FluentValidation.ValidationException("Moving a menu to another category is not supported.");
        if (command.ParentId.HasValue)
        {
            var parents = await context.Menus.AsNoTracking().Where(x => x.CategoryId == menu.CategoryId)
                .Select(x => new { x.Id, x.ParentId }).ToDictionaryAsync(x => x.Id, x => x.ParentId, cancellationToken);
            var visited = new HashSet<Guid> { menu.Id };
            var current = command.ParentId;
            while (current.HasValue)
            {
                if (!visited.Add(current.Value) || !parents.TryGetValue(current.Value, out var parentId))
                    throw new FluentValidation.ValidationException("Invalid menu parent or cycle.");
                current = parentId;
            }
        }

        menu.CategoryId = command.CategoryId;
        menu.ParentId = command.ParentId;
        menu.IsActive = command.IsActive;
        menu.IsHidden = command.IsHidden;
        menu.Title = command.Title;
        menu.Icon = string.IsNullOrWhiteSpace(command.Icon) ? "menu" : command.Icon;
        menu.Order = command.Order;
        menu.Route = command.Route;
        menu.ExternalUrl = command.ExternalUrl;
        menu.PermissionId = command.PermissionId;

        await context.SaveChangesAsync(cancellationToken);
    }
}
