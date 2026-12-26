using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Web.Shared.Util;

/// <summary>Public installation metadata only. Never serialize IConfiguration or secrets.</summary>
public sealed record ProductConfiguration(
    string Key, string DisplayName, string WorkspaceBaseDomain,
    string? LogoLight, string? LogoDark, string? Favicon)
{
    public static ProductConfiguration Read(IConfiguration configuration, bool development)
    {
        string Required(string path, string devDefault)
        {
            var value = configuration[path];
            if (value is null && development) return devDefault;
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{path} must be configured.");
            return value.Trim();
        }

        var key = Required("Product:Key", "eramesh");
        if (key.Length > 40 || !Regex.IsMatch(key, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            throw new InvalidOperationException("Product:Key must be a lower-case product slug.");

        var displayName = Required("Product:DisplayName", "EraMesh");
        if (displayName.Length > 100 || displayName.Any(char.IsControl))
            throw new InvalidOperationException("Product:DisplayName must be at most 100 printable characters.");

        // Preserve the existing authoritative workspace-domain setting used by
        // Identity's security policies. Do not derive it from request headers.
        var domain = Required("Tenant:WorkspaceBaseDomain", "localhost").TrimEnd('.').ToLowerInvariant();
        if (domain.Length > 253 || !Regex.IsMatch(domain,
                @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z") ||
            System.Net.IPAddress.TryParse(domain, out _) ||
            (!development && (!domain.Contains('.') || domain.EndsWith(".localhost", StringComparison.Ordinal))))
            throw new InvalidOperationException("Tenant:WorkspaceBaseDomain must be a valid DNS hostname.");

        string? Asset(string path)
        {
            var value = configuration[path];
            if (string.IsNullOrWhiteSpace(value)) return null;
            // Same-origin static assets only, without query, fragments, encoded
            // escapes, traversal, or executable file extensions.
            if (value.Length > 256 || !Regex.IsMatch(value,
                    @"\A/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+\.(?:png|webp|svg|ico|jpg|jpeg)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new InvalidOperationException($"{path} must be a same-origin image asset path.");
            return value;
        }

        return new ProductConfiguration(key, displayName, domain,
            Asset("Product:LogoLight"), Asset("Product:LogoDark"), Asset("Product:Favicon"));
    }
}
