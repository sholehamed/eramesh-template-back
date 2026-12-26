using Web.Shared.Util;

namespace Server;

public static class ProductConfigurationEndpoints
{
    public static void MapProductConfiguration(this WebApplication app)
    {
        app.MapGet("/api/public/product", (ProductConfiguration product, HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(product);
        })
        .AllowAnonymous()
        .WithName("PublicProductConfiguration")
        .WithTags("Public Configuration");
    }
}
