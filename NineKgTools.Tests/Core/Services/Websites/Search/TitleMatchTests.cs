using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services.Websites.Search;
using NineKgTools.Utils;

namespace NineKgTools.Tests.Core.Services.Websites.Search;

/// <summary>名称一致才能不经确认直接入库，所以两个方向都要查：该认出来的认出来，不该认的不能认。</summary>
public class TitleMatchTests
{
    private static bool IsSame(string name, string title, TopCategory category = TopCategory.Game) =>
        TitleMatch.FromFileName(name, category).IsSame(TitleMatch.Normalize(title));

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
    [InlineData("【第二季】云端列车 - 01", "云端列车")]
    [InlineData("[S2] 云端列车 [01][1080p]", "云端列车")]
    [InlineData("【第二季中字】云端列车 - 01", "云端列车")]
    [InlineData("[某某字幕组][第二季] 云端列车 - 01 [1080p]", "云端列车")]
    [InlineData("[第二季][云端列车][01][1080p]", "云端列车")]
    [InlineData("[外传][云端列车][01][1080p]", "云端列车")]
    [InlineData("[海边篇][云端列车][01][1080p]", "云端列车")]
    [InlineData("云端列车 - 01 [第二季中字]", "云端列车")]
    [InlineData("【某某字幕组 第二季】云端列车 - 01", "云端列车")]
    [InlineData("[某某字幕组 S2][云端列车][01][1080p]", "云端列车")]
    [InlineData("【前传】云端列车 - 01", "云端列车")]
    [InlineData("[前传][云端列车][01][1080p]", "云端列车")]
    [InlineData("【某某字幕组】【后日谈】云端列车 - 01", "云端列车")]
    [InlineData("云端列车.S00E01.1080p.WEB-DL", "云端列车")]
    public void LaterSeasons_AreDifferentEvenForVideo(string name, string title) =>
        Assert.False(IsSame(name, title, TopCategory.Video));

    [Theory]
    [InlineData("【重制版】月下旅馆")]
    [InlineData("【外传】月下旅馆")]
    [InlineData("(体验版) 月下旅馆")]
    [InlineData("[Remastered] 月下旅馆")]
    [InlineData("[月光社] [完全版] 月下旅馆 v1.2")]
    [InlineData("【月光社】【重制版】月下旅馆")]
    [InlineData("[汉化] [DLC] 月下旅馆")]
    [InlineData("【夏日篇】月下旅馆")]
    public void EditionsInLeadingBrackets_BelongToTheName(string name)
    {
        Assert.False(IsSame(name, "月下旅馆"));
        // 本来就不一致，不必再说明括号的问题。
        Assert.Null(Doubt(name, "月下旅馆", circle: "月光社"));
    }

    [Theory]
    [InlineData("【重制版】月下旅馆", "【重制版】月下旅馆")]
    [InlineData("【催眠音声】月下旅馆", "【催眠音声】月下旅馆")]
    [InlineData("[RJ01234567]【海滨】月下旅馆 v1.1", "【海滨】月下旅馆")]
    [InlineData("【海滨】【完全版】月下旅馆", "【海滨】【完全版】月下旅馆")]
    public void BracketsTheSiteTitleAlsoHas_AreTheSameName(string name, string title)
    {
        Assert.True(IsSame(name, title));
        Assert.Null(Doubt(name, title));
    }

    private static string? Doubt(string name, string title, TopCategory category = TopCategory.Game, string? circle = null,
        params string[] authors)
    {
        WorkCreator Person(string person) => new(person, [], [], null, null, null);
        var work = new WorkMetadata("Example", "1", title, new WorkDetails.Game([], [.. authors.Select(Person)], [], [], [], []))
        {
            CategoryId = 1,
            CategoryName = "",
            Category = category,
            Summary = "",
            Description = "",
            Circle = circle == null ? null : new WorkCircle(circle, ["別名の会"], null, null, null),
            Infos = ImmutableDictionary<string, string>.Empty.Add("Publishers", "发行甲, 发行乙")
        };
        return TitleMatch.FindUnexplained(name, category, work);
    }

    [Theory]
    [InlineData("[月光社] 月下旅馆 v1.2")]
    [InlineData("【別名の会】月下旅馆")]
    [InlineData("(C99) [月光社 (某作者)] 月下旅馆 [中国翻訳]")]
    [InlineData("[某作者] 月下旅馆")]
    [InlineData("[别的画师×某作者] 月下旅馆")]
    [InlineData("[发行乙] 月下旅馆")]
    [InlineData("[某某汉化组] 月下旅馆 [中文]")]
    [InlineData("[SLG/官中/PC] 月下旅馆")]
    [InlineData("[240101][RJ01234567] 月下旅馆")]
    [InlineData("月下旅馆")]
    [InlineData("(例大祭18) [月光社] 月下旅馆 [DL版]")]
    [InlineData("【PC】【某某汉化组】月下旅馆")]
    public void LeadingBrackets_WithAKnownMeaning_NeedNoCheck(string name) =>
        Assert.Null(Doubt(name, "月下旅馆", circle: "月光社", authors: "某作者"));

    [Theory]
    [InlineData("[别的社团] 月下旅馆", "别的社团")]
    [InlineData("【月光社】【海滨】月下旅馆", "海滨")]
    [InlineData("(C99) [Another] 月下旅馆", "Another")]
    [InlineData("[Draws] 月下旅馆", "Draws")]
    [InlineData("[全年龄] 月下旅馆", "全年龄")]
    public void LeadingBracket_NothingAccountsFor_IsReported(string name, string text)
    {
        Assert.True(IsSame(name, "月下旅馆"));
        Assert.Equal(text, Doubt(name, "月下旅馆", circle: "月光社"));
    }

    [Theory]
    [InlineData("[某某字幕组] 云端列车 [03][1080p][CHS]")]
    [InlineData("[某某字幕组][云端列车][01][1080p]")]
    [InlineData("[Night-Raws] 云端列车 - 01 (BD 1920x1080 x264)")]
    [InlineData("[SweetSub] 云端列车")]
    [InlineData("[HYSUB]云端列车[01][1080p]")]
    [InlineData("[LoliHouse] 云端列车 - 01 [WebRip 1080p HEVC-10bit AAC]")]
    [InlineData("[Nekomoe kissaten][云端列车][01][1080p][CHS]")]
    [InlineData("【某某字幕组&Moonlit】云端列车 - 01")]
    [InlineData("【某某字幕组】【简日双语字幕】云端列车 - 01")]
    [InlineData("【某某汉化】云端列车 - 01")]
    public void RecognisedReleaseGroups_NeedNoCheck(string name)
    {
        Assert.True(IsSame(name, "云端列车", TopCategory.Video));
        Assert.Null(Doubt(name, "云端列车", TopCategory.Video));
    }

    // 集数和画质只说明这是一集视频，不能证明前面的括号是字幕组。
    [Theory]
    [InlineData("[Moonlit] 云端列车", "Moonlit")]
    [InlineData("[Moonlit][云端列车]", "Moonlit")]
    [InlineData("[Moonlit kissaten][云端列车][01][1080p]", "Moonlit kissaten")]
    [InlineData("[某某&另一个] 云端列车.S01E03.1080p.WEB-DL", "某某&另一个")]
    [InlineData("[某某字幕组][Moonlit] 云端列车 - 01", "Moonlit")]
    [InlineData("【海边】云端列车 - 01", "海边")]
    [InlineData("[海边][云端列车][01][1080p]", "海边")]
    [InlineData("【某某字幕组 海边】云端列车 - 01", "某某字幕组 海边")]
    [InlineData("【某某字幕组海边】云端列车 - 01", "某某字幕组海边")]
    [InlineData("【海边 某某字幕组】云端列车 - 01", "海边 某某字幕组")]
    [InlineData("【海边/某某字幕组】云端列车 - 01", "海边/某某字幕组")]
    [InlineData("【海边中字】云端列车 - 01", "海边中字")]
    [InlineData("[2] 云端列车 [01][1080p]", "2")]
    [InlineData("[2][云端列车][01][1080p]", "2")]
    [InlineData("[C2] 云端列车 - 01", "C2")]
    [InlineData("[DRAWS] 云端列车 - 01", "DRAWS")]
    public void PrefixOfAVideo_NothingAccountsFor_IsReported(string name, string doubt)
    {
        Assert.True(IsSame(name, "云端列车", TopCategory.Video));
        Assert.Equal(doubt, Doubt(name, "云端列车", TopCategory.Video));
    }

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

    [Theory]
    [InlineData("銀の列車'", "銀の列車", "銀の列車'")]
    [InlineData("銀の列車", "銀の列車'", "銀の列車")]
    [InlineData("云端列车。", "云端列车", "云端列车。")]
    [InlineData("云端列车 V2", "云端列车", "云端列车 V2")]
    [InlineData("云端列车 V2", "云端列车V3", "云端列车")]
    [InlineData("【海滨】云端列车", "云端列车", "【海滨】云端列车")]
    public void WhenSeveralNamesMatch_TheClosestSpellingComesFirst(string name, string other, string expected)
    {
        var ranked = Rank(name, 0.5, ("1", other, null), ("2", expected, null));
        Assert.Equal("2", ranked[0].Item.Id);
        Assert.True(ranked[0].SameTitle);
        Assert.All(ranked.Skip(1), c => Assert.False(c.SameTitle && c.Distance == ranked[0].Distance));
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
