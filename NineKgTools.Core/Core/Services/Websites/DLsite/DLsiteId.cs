using System.Text.RegularExpressions;

namespace NineKgTools.Core.Services.Websites.DLsite;

internal static partial class DLsiteId
{
    private const string Pattern = @"[RVB]J[0-9]{6,8}";

    [GeneratedRegex(@"\A" + Pattern + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExactId();

    [GeneratedRegex(Pattern + @"(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedId();

    internal static string? Normalize(string? id) =>
        id != null && ExactId().IsMatch(id) ? id.ToUpperInvariant() : null;

    internal static string? Extract(string name) =>
        EmbeddedId().Match(name) is { Success: true } match ? match.Value.ToUpperInvariant() : null;
}
