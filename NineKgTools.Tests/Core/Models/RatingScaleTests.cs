using NineKgTools.Core.Models.Media;

namespace NineKgTools.Tests.Core.Models;

public class RatingScaleTests
{
    [Theory]
    [InlineData(0f, "未评分", "☆☆☆☆☆")]
    [InlineData(1.6f, "1.6", "★½☆☆☆")]
    [InlineData(3.7f, "3.7", "★★★½☆")]
    [InlineData(5f, "5.0", "★★★★★")]
    public void StarsMatchTheNumber(float rating, string text, string stars)
    {
        Assert.Equal(text, RatingScale.Format(rating));
        Assert.Equal(stars, string.Concat(Enumerable.Range(1, RatingScale.Max).Select(star =>
            RatingScale.Star(rating, star) switch { StarFill.Full => "★", StarFill.Half => "½", _ => "☆" })));
    }
}
