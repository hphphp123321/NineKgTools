using System.Globalization;

namespace NineKgTools.Core.Models.Media;

public enum StarFill
{
    Empty,
    Half,
    Full
}

/// <summary>评分的显示规则，网页和桌面端共用。评分是 0 到 5 的小数，0 表示还没评分。</summary>
public static class RatingScale
{
    public const int Max = 5;

    public static string Format(float rating) =>
        rating > 0 ? rating.ToString("F1", CultureInfo.InvariantCulture) : "未评分";

    /// <param name="star">第几颗星，从 1 数起。评分按最接近的半颗星显示。</param>
    public static StarFill Star(float rating, int star)
    {
        var halves = (int)MathF.Round(rating * 2, MidpointRounding.AwayFromZero);
        return halves >= star * 2 ? StarFill.Full
            : halves == star * 2 - 1 ? StarFill.Half
            : StarFill.Empty;
    }
}
