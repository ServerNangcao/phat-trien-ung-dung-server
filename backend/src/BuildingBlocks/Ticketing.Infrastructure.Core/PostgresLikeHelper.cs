namespace Ticketing.Infrastructure.Core;

/// <summary>
/// Helper escape ký tự wildcard cho PostgreSQL LIKE / ILIKE.
/// </summary>
public static class PostgresLikeHelper
{
    public static string EscapePattern(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        return input
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);
    }
}
