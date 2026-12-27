using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Modules.System.Identity.Application.Abstractions;
using Modules.System.Identity.Domain.Entities;
using Modules.System.Identity.Web.Util;

namespace Modules.System.Identity.Application.Features.ApiResources.Services;

public class ApiResourceSyncService(EndpointDataSource endpointDataSource, IIdentityDbContext db)
{
    // Legacy tag-based discovery is not the reviewed Feature Registry. Never
    // manufacture route-derived aliases for explicitly registered endpoints.
    public async Task SyncMinimalApiResourcesAsync(Guid resourceId, CancellationToken ct = default)
    {
        var resource = await db.Resources.AsNoTracking().Where(x => x.Id == resourceId)
            .Select(x => x.Code).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(resource))
            throw new KeyNotFoundException("Resource not found.");

        var endpoints = endpointDataSource.Endpoints.OfType<RouteEndpoint>().ToArray();
        var reserved = endpoints.Select(e => e.Metadata.GetMetadata<FeatureEndpointMetadata>()?.Key)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<ApiResource>();
        foreach (var endpoint in endpoints)
        {
            if (endpoint.Metadata.GetMetadata<FeatureEndpointMetadata>() is not null ||
                endpoint.Metadata.GetMetadata<ITagsMetadata>()?.Tags.Any(tag =>
                    string.Equals(tag, resource.Trim(), StringComparison.OrdinalIgnoreCase)) != true)
                continue;
            var route = endpoint.RoutePattern.RawText?.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(route) || route.Length > 500) continue;
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
            {
                if (!Enum.TryParse<Domain.Entities.HttpMethod>(method, true, out var verb) || !Enum.IsDefined(verb))
                    continue;
                var key = string.Join('.', route.Replace("/api/", "").Replace("{", "").Replace("}", "")
                    .ToUpperInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries)) + "." + verb;
                if (key.Length > 100 || reserved.Contains(key)) continue;
                var title = endpoint.Metadata.GetMetadata<EndpointTitleMetadata>()?.Title;
                candidates.Add(new ApiResource
                {
                    ResourceId = resourceId, Key = key, Title = string.IsNullOrWhiteSpace(title) ? key : title[..Math.Min(title.Length, 200)],
                    RouteTemplate = route, HttpMethod = verb, Source = ApiSource.Auto,
                    AllowAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null,
                    IsActive = true, IsDeprecated = false
                });
            }
        }
        // Fail closed on ambiguous discovered keys; no arbitrary winner.
        var unique = candidates.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        var keys = unique.Select(x => x.Key).ToArray();
        var existing = await db.ApiResources.Where(x => x.ResourceId == resourceId ||
            keys.Contains(x.Key.ToUpper())).ToListAsync(ct);
        foreach (var candidate in unique)
        {
            var sameKey = existing.FirstOrDefault(x => string.Equals(x.Key, candidate.Key, StringComparison.OrdinalIgnoreCase));
            // Do not rewrite an existing/manual/registry route alias or a key
            // belonging to another resource, irrespective of DB collation.
            if (existing.Any(x => x.ResourceId == resourceId && x.HttpMethod == candidate.HttpMethod &&
                    string.Equals(x.RouteTemplate, candidate.RouteTemplate, StringComparison.OrdinalIgnoreCase) &&
                    x.Id != sameKey?.Id))
                continue;
            if (sameKey is null)
            {
                db.ApiResources.Add(candidate);
                existing.Add(candidate);
            }
            else if (sameKey.ResourceId == resourceId && sameKey.Source == ApiSource.Auto &&
                !reserved.Contains(sameKey.Key))
            {
                sameKey.RouteTemplate = candidate.RouteTemplate;
                sameKey.AllowAnonymous = candidate.AllowAnonymous;
            }
        }
        // Preserve disabled, deprecated and disappeared entries. No grant changes.
        await db.SaveChangesAsync(ct);
    }
}
