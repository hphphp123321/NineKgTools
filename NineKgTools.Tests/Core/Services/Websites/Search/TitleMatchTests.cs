using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services.Websites.Search;
using NineKgTools.Utils;

namespace NineKgTools.Tests.Core.Services.Websites.Search;

/// <summary>名称一致才能不经确认直接入库，所以两个方向都要查：该认出来的认出来，不该认的不能认。</summary>
public class TitleMatchTests
{
    private static bool IsSame(string name, string title, TopCategory category = TopCategory.Game) =>
        TitleMatch.FromFileName(name, category) == TitleMatch.Normalize(title);

    [Theory]
    [InlineData("月下旅馆", "月下旅馆")]
    [InlineData("[月光社] 月下旅馆 v1.2", "月下旅馆")]
    [InlineData("月下旅馆 Ver.1.02", "月下旅馆")]
    [InlineData("【月光社】月下旅馆（汉化版）", "月下旅馆")]
    [InlineData("[某某汉化组] 月下旅馆 [中文][1080p]", "月下旅馆")]
    [InlineData("[夜光社团] 雨夜书店 (音声)", "雨夜书店")]
    [InlineData("RJ01234567 雨夜书店 [20240101]", "雨夜书店")]
    [InlineData("月下旅馆Ⅱ", "月下旅馆 II")]
    [InlineData("ＡＢＣ　冒险", "abc冒险")]
    [InlineData("Fate stay night", "Fate/stay night")]
    [InlineData("Dr.Stone", "Dr.STONE")]
    [InlineData("雨夜书店～静谧的声音～", "雨夜书店 〜静谧的声音〜")]
    [InlineData("Tom & Jerry", "Tom &amp; Jerry")]
    [InlineData("[月下旅馆]", "月下旅馆")]
    [InlineData("Star.Voyager.v1.5.6-GOG", "Star Voyager")]
    public void SameName_IgnoresLabelsPunctuationAndWidth(string name, string title) => Assert.True(IsSame(name, title));

    [Theory]
    [InlineData("云端列车 - 01")]
    [InlineData("云端列车 第01话")]
    [InlineData("云端列车 EP01")]
    [InlineData("云端列车 S01E02")]
    [InlineData("[某某字幕组] 云端列车 [03][1080p][CHS]")]
    [InlineData("云端列车 - 01v2")]
    [InlineData("[某某字幕组][云端列车][01][HEVC-10bit 1080p]")]
    [InlineData("【某某字幕组】★10月新番★[云端列车][01-12 Fin][1080p][简体]")]
    [InlineData("[某某字幕组] 云端列车 [全12话][BDRip 1080p]")]
    [InlineData("云端列车.S01E03.1080p.WEB-DL.H264")]
    public void EpisodeNumbers_AreIgnoredForVideoOnly(string name)
    {
        Assert.True(IsSame(name, "云端列车", TopCategory.Video));
        Assert.False(IsSame(name, "云端列车", TopCategory.Audio));
    }

    [Theory]
    [InlineData("月下旅馆", "月下旅馆 II")]
    [InlineData("月下旅馆 2", "月下旅馆")]
    [InlineData("月下旅馆", "月下旅馆 ～雨夜的客人～")]
    [InlineData("月下旅馆 (第二季)", "月下旅馆")]
    [InlineData("月下旅馆 (外传)", "月下旅馆")]
    [InlineData("月下旅馆 重制版", "月下旅馆")]
    [InlineData("轻音!", "轻音!!")]
    [InlineData("冒险+", "冒险")]
    [InlineData("v2", "v3")]
    public void SequelsSubtitlesAndEditions_AreDifferentNames(string name, string title) => Assert.False(IsSame(name, title));

    [Theory]
    [InlineData("云端列车 S02E01", "云端列车")]
    [InlineData("云端列车 2 - 01", "云端列车")]
    [InlineData("云端列车.S02E03.1080p.WEB-DL.H264", "云端列车")]
    [InlineData("[某某字幕组][云端列车 第二季][01][1080p]", "云端列车")]
    [InlineData("[某某字幕组][云端列车][外传][01][1080p]", "云端列车")]
    public void LaterSeasons_AreDifferentEvenForVideo(string name, string title) =>
        Assert.False(IsSame(name, title, TopCategory.Video));

    private static IReadOnlyList<RankedCandidate> Rank(string name, double minimum, params (string Id, string Title, string? Alt)[] works) =>
        RelevanceScorer.RankById(works.Select(w => new MediaSearchResult { Id = w.Id, Title = w.Title, AltTitle = w.Alt, SearchKey = name }),
            MediaNameSplitter.ExtractKeywords(name), TitleMatch.FromFileName(name, TopCategory.Game), minimum);

    [Fact]
    public void ExactName_RanksFirstWhateverTheSiteReturnsFirst()
    {
        var ranked = Rank("月下旅馆", 0.8, ("2", "月下旅馆 II", null), ("3", "月下旅馆 外传集", null), ("1", "月下旅馆", null));
        Assert.Equal(["1", "2", "3"], ranked.Select(c => c.Item.Id));
        Assert.Equal((1, true), (ranked[0].Score, ranked[0].SameTitle));
        // 只是相近的名字不能显示成满分。
        Assert.All(ranked.Skip(1), c => { Assert.False(c.SameTitle); Assert.InRange(c.Score, 0.68, 0.995); });
    }

    [Fact]
    public void AlternativeName_CountsWhenItIsTheCloserOne()
    {
        var chosen = Assert.Single(Rank("云端列车", 0.8, ("1", "雲の列車", "云端列车"), ("2", "別の作品", "另一部作品")));
        Assert.Equal(("1", 1d, true), (chosen.Item.Id, chosen.Score, chosen.SameTitle));
        Assert.Empty(Rank("云端列车", 0.8, ("1", "雲の列車", null)));
    }

    [Fact]
    public void Threshold_AppliesToExactNamesToo() => Assert.Empty(Rank("月下旅馆", 2, ("1", "月下旅馆", null)));
}
