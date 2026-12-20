using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class ListColumnTests : LibraryFixture
{
    [Fact]
    public async Task SeparatorsInsideValues_SurviveSavingAndListing()
    {
        var media = Audio("A.mp3", "分号作品");
        media.Links = [new Uri("https://example.com/item;jsessionid=abc?a=1;b=2"), new Uri("https://example.org/plain")];
        media.Infos = new() { ["备注"] = "A; B=C", ["发行"] = "2024=first" };
        media.AliasTitles = ["Alias; with semicolon", "普通别名"];
        await SaveAsync(media);
        await SaveAsync(Audio("B.mp3", "另一部"));

        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var page = service.Run(s => s.GetPagedMediaList(new MediaQueryParameters()).ToList());
        Assert.Equal(2, page.Count);
        var saved = page.Single(m => m.Title == "分号作品");
        Assert.Equal(media.Links, saved.Links);
        Assert.Equal(media.Infos, saved.Infos);
        Assert.Equal(media.AliasTitles, saved.AliasTitles);

        // 详情保存后再读一次，确认写回的也是同一份内容。
        var edit = (await service.LoadEditAsync(saved.Id))!;
        edit.Draft.Summary = "已编辑";
        var reloaded = (await service.SaveEditAsync(edit)).Draft;
        Assert.Equal(media.Links, reloaded.Links);
        Assert.Equal(media.Infos, reloaded.Infos);
        Assert.Equal(media.AliasTitles, reloaded.AliasTitles);
    }

    [Fact]
    public async Task OneDamagedRow_DoesNotBreakTheWholeList()
    {
        await SaveAsync(Audio("A.mp3", "损坏"));
        await SaveAsync(Audio("B.mp3", "正常"));
        using (var scope = Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            await db.Database.ExecuteSqlRawAsync(
                "UPDATE Medias SET Links = 'not json', Infos = '[1,2]', AliasTitles = '{{\"a\":1}}' WHERE Title = '损坏'");
        }

        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var all = await service.RunAsync(s => s.GetAllMedia());
        Assert.Equal(2, all.Count);
        var damaged = all.Single(m => m.Title == "损坏");
        Assert.Empty(damaged.Links);
        Assert.Empty(damaged.Infos);
        Assert.Empty(damaged.AliasTitles);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a;b")]
    [InlineData("{\"k\":\"v\"}")]
    [InlineData("[\"unterminated")]
    public void MalformedLists_ReadAsEmpty(string? stored) => Assert.Empty(JsonColumns.ReadStrings(stored));

    [Fact]
    public void Readers_KeepUsableEntriesOnly()
    {
        Assert.Equal(["a", "1", "true"], JsonColumns.ReadStrings("""["a", "", null, 1, true]"""));
        Assert.Equal(["https://example.com/a;b"], JsonColumns.ReadLinks(
            """["https://example.com/a;b", "relative/path", "/unix/path", "not a url"]""").Select(l => l.AbsoluteUri));
        Assert.Equal(new Dictionary<string, string> { ["k"] = "v", ["n"] = "3", ["e"] = "" },
            JsonColumns.ReadInfos("""{"k":"v","n":3,"e":null}"""));
        Assert.Empty(JsonColumns.ReadInfos("k=v;x=y"));
    }

    [Fact]
    public void Writers_RoundTripSpecialCharacters()
    {
        string[] values = ["引号\"", "反斜杠\\", "分号;", "换行\n", "日本語"];
        Assert.Equal(values, JsonColumns.ReadStrings(JsonColumns.Write(values)));
        Assert.Contains("日本語", JsonColumns.Write(values));
        var infos = new Dictionary<string, string> { ["键=;"] = "值;=\"" };
        Assert.Equal(infos, JsonColumns.ReadInfos(JsonColumns.Write(infos)));
    }
}
