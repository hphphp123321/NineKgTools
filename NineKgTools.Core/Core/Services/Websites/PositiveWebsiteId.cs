using System.Globalization;

namespace NineKgTools.Core.Services.Websites;

internal static class PositiveWebsiteId
{
    public static bool TryParse(string id, out int number) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out number)
        && number > 0;

    public static string? Normalize(string id) =>
        TryParse(id, out var value) ? value.ToString(CultureInfo.InvariantCulture) : null;
}
