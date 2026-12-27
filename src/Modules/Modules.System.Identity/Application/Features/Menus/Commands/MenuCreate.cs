using Application.Shared.Abstractions.Mapping;
using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;

namespace Modules.System.Identity.Application.Features.Menus.Commands
{
    public record MenuCreateCommand : MapTo<Menu>, ICommand<Guid>
    {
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
    public class MenuCreateCommandValidator : AbstractValidator<MenuCreateCommand>
    {
        public MenuCreateCommandValidator()
        {
            RuleFor(x => x.Title)
            .NotEmpty()
            .MaximumLength(200);

            RuleFor(x => x.Order)
                .GreaterThanOrEqualTo<MenuCreateCommand, short>(0);

            RuleFor(x => x.Icon).MaximumLength(50);
            RuleFor(x => x).Must(x => string.IsNullOrWhiteSpace(x.Route) || string.IsNullOrWhiteSpace(x.ExternalUrl))
                .WithMessage("A menu cannot have both a route and an external URL.");
            RuleFor(x => x.CategoryId)
                .NotEmpty();
        }
    }
    public class MenuCreateCommandHandler(IIdentityDbContext dbContext, IMapper mapper) : ICommandHandler<MenuCreateCommand, Guid>
    {
        public async Task<Guid> Handle(MenuCreateCommand command, CancellationToken cancellationToken)
        {
            if (!await dbContext.MenuCategories.AnyAsync(x => x.Id == command.CategoryId, cancellationToken))
                throw new FluentValidation.ValidationException("Unknown menu category.");
            if (command.ParentId.HasValue &&
                !await dbContext.Menus.AnyAsync(x => x.Id == command.ParentId && x.CategoryId == command.CategoryId, cancellationToken))
                throw new FluentValidation.ValidationException("Menu parent must belong to the same category.");

            Menu entity = mapper.Map<Menu>(command);
            entity.Icon = string.IsNullOrWhiteSpace(command.Icon) ? "menu" : command.Icon;

            await dbContext.Menus.AddAsync(entity, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            return entity.Id;
        }
    }
}
