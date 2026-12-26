using Application.Shared.Abstractions.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Infrastructure.Shared.Persistence.Contexts
{
    public class BaseDbContext : DbContext, IBaseDbContext
    {
        public BaseDbContext(DbContextOptions options) : base(options)
        {
        }
       
        protected BaseDbContext()
        {
        }
    }
}
