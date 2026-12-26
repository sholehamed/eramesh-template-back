using Microsoft.Extensions.DependencyInjection;

namespace Web.Shared
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddBaseApiServices(this IServiceCollection services)
        {
            services.AddHttpContextAccessor();

            return services;
        }
    }
}