using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System.Text.RegularExpressions;

namespace Modules.System.Identity.Infrastructure.Persistence.Configurations;

/// <summary>Provider-specific rendering of the existing code-owned check/filtered-index predicates, never user SQL.</summary>
internal static partial class IdentityRelationalSql
{
    internal const string PostgreSqlModel = "Identity:PostgreSqlModel";

    internal static string For<TEntity>(EntityTypeBuilder<TEntity> builder, string sql) where TEntity : class
    {
        if (builder.Metadata.Model.FindAnnotation(PostgreSqlModel)?.Value is not true)
            return sql;

        // Only existing numeric boolean predicates need this conversion.
        // Numeric amount/count/version comparisons retain their original semantics.
        sql = sql.Replace("[IsMain] = 1", "[IsMain] = TRUE", StringComparison.Ordinal)
            .Replace("[IsUnlimited] = 1", "[IsUnlimited] = TRUE", StringComparison.Ordinal)
            .Replace("[CanRead] = 1", "[CanRead] = TRUE", StringComparison.Ordinal)
            .Replace("[CanWrite] = 1", "[CanWrite] = TRUE", StringComparison.Ordinal);
        return BracketedIdentifier().Replace(sql, match => "\"" + match.Groups[1].Value + "\"");
    }

    [GeneratedRegex(@"\[([A-Za-z_][A-Za-z0-9_]*)\]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketedIdentifier();
}
