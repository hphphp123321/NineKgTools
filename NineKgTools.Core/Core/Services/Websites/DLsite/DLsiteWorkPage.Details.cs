using System.Collections.Immutable;
using System.Globalization;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Game;

namespace NineKgTools.Core.Services.Websites.DLsite;

internal sealed partial class DLsiteWorkPage
{
    internal static Category Classify(string kind, string format = "")
    {
        var type = format.ToUpperInvariant();
        if (type.Contains("MP4") || type.Contains("WMV") || type.Contains("MPEG") || kind.Contains("视频"))
            return StaticCategories.HAnime;
        if (kind.Contains("ASMR", StringComparison.OrdinalIgnoreCase) || kind.Contains("音声"))
            return StaticCategories.Asmr;
        if (type.Contains("MP3") || type.Contains("WAV") || type.Contains("FLAC"))
            return StaticCategories.OtherAudio;
        if (kind.Contains("漫画") || kind.Contains("单行本")) return StaticCategories.Manga;
        if (type.Contains("PDF")) return StaticCategories.OtherPicture;
        if (kind.Contains("角色扮演")) return StaticCategories.RpgGame;
        if (kind.Contains("模拟")) return StaticCategories.SlgGame;
        if (kind.Contains("动作")) return StaticCategories.ActGame;
        if (kind.Contains("冒险")) return StaticCategories.AvgGame;
        if (kind.Contains("射击")) return StaticCategories.StgGame;
        if (type.Contains("软件") || type.Contains("EXE") || kind.Contains("游戏")) return StaticCategories.OtherGame;
        return StaticCategories.Unknown;
    }

    private static WorkCircle Group(string name) => new(name, [], null, null, null);

    public WorkCircle? Circle
    {
        get
        {
            var maker = _root.SelectSingleNode("//table[@id='work_maker']//span[@itemprop='brand']")
                ?? _root.SelectSingleNode("//span[contains(concat(' ', normalize-space(@class), ' '), ' maker_name ')]");
            var name = Text(maker);
            return name.Length > 0 ? Group(name) : null;
        }
    }

    private ImmutableArray<WorkCreator> People(CreatorType role, params string[] keys) =>
        [.. Names(keys).Distinct(StringComparer.Ordinal).Select(name => new WorkCreator(name, [role], [], null, null, null))];

    private int Count(params string[] keys)
    {
        var value = Field(keys).TrimEnd('页', '话', '集').TrimEnd();
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : 0;
    }

    public WorkDetails Details()
    {
        var artists = People(CreatorType.Illustrator, "插画", "原画");
        var authors = People(CreatorType.Author, "作者");
        if (Category.TopCategory == TopCategory.Picture)
        {
            var pages = Count("页数");
            return new WorkDetails.Picture(pages, authors, People(CreatorType.Actor, "演员"), artists)
                { EstimateCountFromSource = true };
        }

        var voices = People(CreatorType.VoiceActor, "声优");
        var writers = People(CreatorType.ScreenWriter, "剧情", "剧本");
        var musicians = People(CreatorType.Musician, "音乐");
        return Category.TopCategory switch
        {
            TopCategory.Audio => new WorkDetails.Audio(authors, voices, writers, artists, musicians),
            TopCategory.Game => new WorkDetails.Game(Platforms(), authors, voices, writers, artists, musicians),
            TopCategory.Video => new WorkDetails.Video(Count("话数", "集数"),
                [.. Names("制作", "动画制作", "制作方").Distinct().Select(Group)], People(CreatorType.Director, "导演"),
                [.. voices, .. People(CreatorType.Actor, "演员")], writers, artists, musicians)
                { EstimateCountFromSource = true },
            _ => throw new NotSupportedException($"不支持的 DLsite 分类 {Category.Name}")
        };
    }

    private ImmutableArray<Platform> Platforms()
    {
        var table = _root.SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' os_popup_body ')]//table");
        if (table?.SelectNodes(".//tr[td]") is not { } rows) return [];
        var result = new List<Platform>();
        foreach (var row in rows)
        {
            var cells = row.SelectNodes("td");
            if (cells.Count != 2 || Text(cells[1]) is "" or "-" or "－" or "—") continue;
            var platform = Text(cells[0]).ToLowerInvariant() switch
            {
                "windows" => Platform.Windows,
                "android" => Platform.Android,
                "ios" => Platform.iOS,
                "mac" or "macos" => Platform.Mac,
                "linux" => Platform.Linux,
                _ => Platform.Other
            };
            if (!result.Contains(platform)) result.Add(platform);
        }
        return [.. result];
    }
}
