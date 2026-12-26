using Microsoft.AspNetCore.Components;
using MudBlazor;
using MudBlazor.Utilities;
using NineKgTools.Components.Common;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Websites;
using Serilog;

namespace NineKgTools.Pages.Websites;

public partial class WebsitePage : ComponentBase
{
    [Inject] private ConfigStore SettingsStore { get; set; } = null!;
    private Config Config => SettingsStore.Current;
    [Inject] private ScopedOperation<WebsiteService> WebsiteService { get; set; } = null!;

    private WebsiteCatalog _catalog = null!;
    private WebsiteConfig _websiteConfig = new();
    private readonly SavedContent _saved = new();

    #region 拖拽标识符常量

    private const string SitesIdentifier = "websites";
    private const string VideoIdentifier = "video";
    private const string AudioIdentifier = "audio";
    private const string PictureIdentifier = "image";
    private const string TextIdentifier = "text";
    private const string GameIdentifier = "game";
    private const string UnknownIdentifier = "unknown";

    #endregion

    #region 分类拖拽区域定义

    private record CategoryZoneInfo(
        string Label, string Icon, Color Color, string Identifier,
        TopCategory Category, string BorderClass);

    private static readonly CategoryZoneInfo[] CategoryZones =
    [
        new("视频", Icons.Material.Filled.SmartDisplay, Color.Primary, VideoIdentifier, TopCategory.Video, "card-bordered-primary"),
        new("音频", Icons.Material.Filled.Mic, Color.Secondary, AudioIdentifier, TopCategory.Audio, "card-bordered-secondary"),
        new("图片", Icons.Material.Filled.Image, Color.Warning, PictureIdentifier, TopCategory.Picture, "card-bordered-warning"),
        new("文本", Icons.Material.Filled.TextFields, Color.Tertiary, TextIdentifier, TopCategory.Text, "card-bordered-tertiary"),
        new("游戏", Icons.Material.Filled.SportsEsports, Color.Info, GameIdentifier, TopCategory.Game, "card-bordered-info"),
        new("未知", Icons.Material.Filled.Help, Color.Default, UnknownIdentifier, TopCategory.Unknown, "card-bordered-default"),
    ];

    #endregion

    #region 拖拽数据模型

    private class SiteDropItem
    {
        public required string Name { get; init; }
        public required string Identifier { get; set; }
        public int Order { get; set; }
        public Color Color { get; set; }

        public SiteDropItem Clone() => new()
        {
            Name = Name,
            Identifier = Identifier,
            Order = Order,
            Color = Color,
        };
    }

    private readonly List<SiteDropItem> _sitesItems = [];

    // 只在这里定制内置站点的品牌素材和专属设置。新站点默认使用通用卡片。
    // 徽标只用随应用分发的图片或内置图标，不从站点的 CDN 外链，离线部署时卡片也能正常显示。
    private record SitePresentation(Color Color, string Theme, string? Logo = null, string? Url = null,
        string? Description = null, Action? OpenSettings = null, string? Icon = null);

    private SitePresentation Presentation(string name) => name switch
    {
        "DLsite" => new(Color.Primary, "primary", "data/images/logo-dlsite.webp",
            "https://www.dlsite.com/maniax/", "可选用浏览器获取评分。", () => _dlsiteSettingsVisible = true),
        "Bangumi" => new(Color.Secondary, "secondary", "data/images/logo-bangumi.png",
            "https://bangumi.tv/", "使用个人 API Key 查询条目。", () => _bangumiSettingsVisible = true),
        "Steam" => new(Color.Info, "info", null,
            "https://store.steampowered.com/", "使用公开 Storefront API，可设置语言和地区。", () => _steamSettingsVisible = true,
            Icons.Custom.Brands.Steam),
        _ => new(Color.Primary, "primary")
    };

    #endregion

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _websiteConfig = Config.Website.Copy();
        _catalog = WebsiteService.Run(service => service.Catalog);
        InitSitesItems();
        _saved.Remember(ConfigForSave());
    }

    private void InitSitesItems()
    {
        foreach (var site in _catalog.Sites)
            _sitesItems.Add(new SiteDropItem
            {
                Name = site.Name, Identifier = SitesIdentifier, Color = Presentation(site.Name).Color, Order = _sitesItems.Count
            });

        foreach (var zone in CategoryZones)
        foreach (var name in _websiteConfig.Priority.For(zone.Category))
            _sitesItems.Add(new SiteDropItem
            {
                Name = _catalog.Find(name)?.Name ?? name, Identifier = zone.Identifier,
                Color = zone.Color, Order = _sitesItems.Count
            });
    }

    // 优先级来自拖放区，其余来自各站点的设置。
    private WebsiteConfig ConfigForSave()
    {
        var config = _websiteConfig.Copy();
        foreach (var zone in CategoryZones)
        {
            var priority = config.Priority.For(zone.Category);
            priority.Clear();
            priority.AddRange(_sitesItems.Where(item => item.Identifier == zone.Identifier)
                .OrderBy(item => item.Order).Select(item => item.Name));
        }
        return config;
    }

    private async Task _saveConfig()
    {
        _saveProcessing = true;

        try
        {
            Log.Debug("保存网站配置项");

            // 写不进去时恢复原样，不让别的页面保存时带进文件
            var website = ConfigForSave();
            await _saved.SaveAsync(website, () => SettingsStore.UpdateAsync(config =>
            {
                var before = config.Website;
                config.Website = website;
                return () => config.Website = before;
            }));

            Snackbar.Add("保存网站配置成功", Severity.Success);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存网站配置失败");
            Snackbar.Add("保存失败，请检查配置后重试", Severity.Error);
        }
        finally
        {
            _saveProcessing = false;
        }
    }

    private void ItemUpdated(MudItemDropInfo<SiteDropItem> dropItem)
    {
        if (dropItem.Item == null) return;
        var newZone = dropItem.DropzoneIdentifier;
        var oldZone = dropItem.Item.Identifier;

        if (oldZone == SitesIdentifier && newZone != SitesIdentifier)
        {
            var clone = dropItem.Item.Clone();
            clone.Identifier = oldZone;
            _sitesItems.Add(clone);
        }

        dropItem.Item.Identifier = newZone;

        var indexOffset = 0;

        if (newZone != SitesIdentifier)
        {
            var preceding = CategoryZones.TakeWhile(z => z.Identifier != newZone)
                .Select(z => z.Identifier).Prepend(SitesIdentifier).ToHashSet();
            indexOffset = _sitesItems.Count(item => preceding.Contains(item.Identifier));

            dropItem.Item.Color = CategoryZones.First(zone => zone.Identifier == newZone).Color;
        }

        _sitesItems.UpdateOrder(dropItem, item => item.Order, indexOffset);
        RefreshDragContainer();
    }

    private void OnSiteChipClose(SiteDropItem item)
    {
        _sitesItems.Remove(item);
        RefreshDragContainer();
    }

    private bool CanSiteDrop(SiteDropItem siteItem, TopCategory category, string identifier)
    {
        if (siteItem.Identifier != SitesIdentifier && siteItem.Identifier != identifier)
            return false;

        var alreadyExists = _sitesItems.Any(x => x.Identifier == identifier && string.Equals(x.Name, siteItem.Name, StringComparison.OrdinalIgnoreCase));
        if (alreadyExists && siteItem.Identifier == SitesIdentifier)
            return false;

        return _catalog.Find(siteItem.Name)?.Supports(category) == true;
    }
}
