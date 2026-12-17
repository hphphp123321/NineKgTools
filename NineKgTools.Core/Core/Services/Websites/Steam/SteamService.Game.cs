using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites.Steam.Models;
using Serilog;

namespace NineKgTools.Core.Services.Websites.Steam;

public partial class SteamService
{
    private async Task<WorkMetadata> CreateGameAsync(SteamAppData data, WebsiteLocale locale,
        IProgressReporter? reporter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var appId = data.SteamAppid.ToString(CultureInfo.InvariantCulture);
        var category = data.Categories is { Count: > 0 }
            ? InferGameCategory(data.Genres, data.Categories)
            : StaticCategories.OtherGame;

        var platforms = ImmutableArray.CreateBuilder<Platform>();
        if (data.Platforms?.Windows == true) platforms.Add(Platform.Windows);
        if (data.Platforms?.Mac == true) platforms.Add(Platform.Mac);
        if (data.Platforms?.Linux == true) platforms.Add(Platform.Linux);
        var game = new WorkDetails.Game(platforms.ToImmutable(), [], [], [], [], []);

        var links = ImmutableArray.CreateBuilder<Uri>();
        links.Add(new Uri($"https://store.steampowered.com/app/{appId}"));
        if (Uri.TryCreate(data.Website, UriKind.Absolute, out var website)) links.Add(website);

        var infos = ImmutableDictionary.CreateBuilder<string, string>();
        infos["SteamAppId"] = appId;
        WorkCircle? developer = null;
        if (data.Developers is { Count: > 0 })
        {
            developer = new WorkCircle(data.Developers[0], [], null, null, null);
            infos["Developers"] = string.Join(", ", data.Developers);
        }
        if (data.Publishers is { Count: > 0 }) infos["Publishers"] = string.Join(", ", data.Publishers);
        var rating = 0f;
        if (data.Metacritic is { Score: > 0 } review)
        {
            infos["Metacritic"] = review.Score.ToString(CultureInfo.InvariantCulture);
            rating = review.Score / 20f;
        }

        var tags = await ParseTagsAsync(data, ct);
        if (reporter != null)
            await reporter.DebugAsync($"[Steam/Game] {data.Name}，平台 {string.Join(", ", game.Platforms)}，标签 {tags.Length} 个");

        ct.ThrowIfCancellationRequested();
        return new WorkMetadata(Name, appId, data.Name, game)
        {
            Locale = locale,
            CategoryId = category.Id,
            CategoryName = category.Name,
            Category = category.TopCategory,
            Summary = CleanHtml(data.ShortDescription) ?? "暂无简介",
            Description = CleanHtml(data.DetailedDescription ?? data.AboutTheGame) ?? "暂无描述",
            ReleaseDate = ParseReleaseDate(data.ReleaseDate?.Date),
            Poster = ImageFromUrl(data.HeaderImage),
            Pictures = [.. (data.Screenshots ?? []).Select(s => ImageFromUrl(s.PathFull) ?? ImageFromUrl(s.PathThumbnail))
                .OfType<WorkImage>()],
            Links = links.ToImmutable(),
            Tags = tags,
            Circle = developer,
            Infos = infos.ToImmutable(),
            Rating = rating
        };
    }

    private static WorkImage? ImageFromUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? new WorkImage("", uri, null, null, 0, 0) : null;

    private async Task<ImmutableArray<WorkTag>> ParseTagsAsync(SteamAppData data, CancellationToken ct)
    {
        var names = (data.Genres ?? []).Select(g => g.Description)
            .Concat((data.Categories ?? []).Select(c => c.Description))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var tags = ImmutableArray.CreateBuilder<WorkTag>();
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var tag = await tagService.GetTagByNameAsync(name);
            if (tag != null) tags.Add(new WorkTag(tag.Name, tag.Description, tag.TopTag?.Name));
        }
        return tags.ToImmutable();
    }

    /// <summary>
    /// 推断游戏子分类：根据 genres / categories 中常见关键词映射
    /// </summary>
    private static Category InferGameCategory(List<SteamGenre>? genres, List<SteamCategory>? categories)
    {
        var names = new List<string>();
        if (genres != null) names.AddRange(genres.Select(g => g.Description ?? string.Empty));
        if (categories != null) names.AddRange(categories.Select(c => c.Description ?? string.Empty));

        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var lower = name.ToLowerInvariant();

            if (lower.Contains("rpg") || lower.Contains("role-playing") || lower.Contains("角色扮演"))
                return StaticCategories.RpgGame;
            if (lower.Contains("action") || lower.Contains("动作"))
                return StaticCategories.ActGame;
            if (lower.Contains("adventure") || lower.Contains("冒险"))
                return StaticCategories.AvgGame;
            if (lower.Contains("shooter") || lower.Contains("射击"))
                return StaticCategories.StgGame;
            if (lower.Contains("simulation") || lower.Contains("strategy") || lower.Contains("模拟") || lower.Contains("策略"))
                return StaticCategories.SlgGame;
        }

        return StaticCategories.OtherGame;
    }

    /// <summary>
    /// 去除 HTML 标签，保留纯文本
    /// </summary>
    private static string? CleanHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        try
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var text = doc.DocumentNode.InnerText;
            text = System.Net.WebUtility.HtmlDecode(text);
            // 压缩多余空白
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return html;
        }
    }

    /// <summary>
    /// 解析 Steam release_date.date 字符串。格式因 language 参数而异
    /// - english: "10 Oct, 2007"
    /// - schinese: "2007 年 10 月 10 日"
    /// - japanese: "2007年10月10日"
    /// </summary>
    private static DateTime? ParseReleaseDate(string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;

        // 常规尝试
        if (DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        // 英文格式 "10 Oct, 2007" / "Oct 10, 2007"
        var formats = new[]
        {
            "d MMM, yyyy",
            "d MMMM, yyyy",
            "MMM d, yyyy",
            "MMMM d, yyyy",
            "yyyy-MM-dd",
            "yyyy/MM/dd",
        };
        if (DateTime.TryParseExact(date, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return parsed;
        }

        // 中文 / 日文："2007 年 10 月 10 日" / "2007年10月10日"
        var match = Regex.Match(date, @"(\d{4})\s*[年/-]\s*(\d{1,2})\s*[月/-]\s*(\d{1,2})");
        if (match.Success)
        {
            var y = int.Parse(match.Groups[1].Value);
            var m = int.Parse(match.Groups[2].Value);
            var d = int.Parse(match.Groups[3].Value);
            try { return new DateTime(y, m, d); }
            catch { return null; }
        }

        // 仅有年份 "2024"
        if (Regex.IsMatch(date, @"^\d{4}$") && int.TryParse(date, out var year) && year > 0)
        {
            return new DateTime(year, 1, 1);
        }

        Log.Debug("Steam 无法解析发售日期: {Date}", date);
        return null;
    }
}
