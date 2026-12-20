using NineKgTools.Utils;

namespace NineKgTools.Tests.Utils;

public class StringSimilarityCalculatorTests
{
    // 规范化只保留英文、数字、汉字和假名。其余文字和符号去掉后是空串，没有可比较的内容。
    [Theory]
    [InlineData("演示", "[]")]
    [InlineData("[]", "[]")]
    [InlineData("demo", "한국어")]
    [InlineData("Война и мир", "demo")]
    [InlineData("♥", "演示音频")]
    [InlineData("", "demo")]
    [InlineData("   ", "")]
    public void NothingComparable_ScoresZeroInsteadOfFailing(string first, string second)
    {
        Assert.Equal(0, StringSimilarityCalculator.GetAverageSimilarity(first, second));
        Assert.Equal(0, StringSimilarityCalculator.GetOverlapCoefficientSimilarity(first, second));
        Assert.Equal(0, StringSimilarityCalculator.GetCosineSimilarity(first, second));
        Assert.Equal(0, StringSimilarityCalculator.GetLevenshteinSimilarity(first, second));
        Assert.Equal(0, StringSimilarityCalculator.GetJaroWinklerSimilarity(first, second));
        Assert.Equal(0, StringSimilarityCalculator.GetJaccardSimilarity(first, second));
        Assert.Equal(0, StringSimilarityCalculator.GetQGramsSimilarity(first, second));
    }

    [Fact]
    public void ComparableText_IsScoredAsBefore()
    {
        Assert.Equal(1, StringSimilarityCalculator.GetAverageSimilarity("Demo Game", "demo-game!"), 6);
        var close = StringSimilarityCalculator.GetAverageSimilarity("Night Flight", "Nite Flight");
        var far = StringSimilarityCalculator.GetAverageSimilarity("Night Flight", "完全不同的标题");
        Assert.InRange(close, 0.3, 1);
        Assert.True(close > far);
        Assert.False(double.IsNaN(far));
    }
}
