using NineKgTools.Core.Models.Categories;

namespace NineKgTools.Tests.Core.Models;

public class TopCategoryTests
{
    [Fact]
    public void CountsCoverEveryTypeAndAddUpToTheTotal()
    {
        Assert.Equal(Enum.GetValues<TopCategory>().Order(), TopCategoryExtensions.All.Order());

        TopCategory[] items = [TopCategory.Video, TopCategory.Audio, TopCategory.Audio, TopCategory.Text];
        var counts = items.CountByTopCategory(item => item);
        Assert.Equal(1, counts[TopCategory.Text]);
        Assert.Equal(0, counts[TopCategory.Game]);
        Assert.Equal(items.Length, counts.Values.Sum());
    }
}
