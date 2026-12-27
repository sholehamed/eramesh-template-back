using Application.Shared.Abstractions.Mapping;
using Application.Shared.Abstractions.Messaging;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;

namespace Modules.System.Identity.Application.Features.MenuCategories.Commands
{
    public record MenuCategoryCreateCommand : MapTo<MenuCategory>, ICommand<Guid>
    {
        public required string Title { get; set; }
        public short Order { get; set; }
        public bool IsActive { get; set; }
    }
    public class MenuCategoryCreateCommandValidator : AbstractValidator<MenuCategoryCreateCommand>
    {
        public MenuCategoryCreateCommandValidator()
        {
            RuleFor(x => x.Title).NotEmpty().MaximumLength(150);
            RuleFor(x => x.Order).GreaterThanOrEqualTo((short)0);
        }
    }
    public class MenuCategoryCreateCommandHandler(IIdentityDbContext dbContext, IMapper mapper) : ICommandHandler<MenuCategoryCreateCommand, Guid>
    {
        public async Task<Guid> Handle(MenuCategoryCreateCommand command, CancellationToken cancellationToken)
        {
            MenuCategory entity = mapper.Map<MenuCategory>(command);

            await dbContext.MenuCategories.AddAsync(entity,cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            return entity.Id;
        }
    }
}
