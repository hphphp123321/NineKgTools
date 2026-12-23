using Bunit;
using Bunit.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Components.Medias;
using NineKgTools.Core.DbContexts;

namespace NineKgTools.Web.Tests;

public class ManualAddDialogTests : WebTest
{
    /// <summary>资料是对着打开时的那个文件填的。之后换掉了，填写的内容要留着，用户核对之后再点一次才入库。</summary>
    [Fact]
    public async Task FileReplacedMeanwhile_KeepsTheInputUntilTheUserHasChecked()
    {
        var path = Path.Combine(Folder("手动添加"), "作品.mp3");
        await File.WriteAllTextAsync(path, "原来的");
        var adding = Dialogs.InvokeAsync(() => Services.GetRequiredService<ManualAddMediaHelper>().OpenByPathAsync(path));
        Dialogs.WaitForElement(".manual-add-body");
        Task SubmitAsync() => Dialogs.ClickAsync("button", "入库并补资料");
        var title = Dialogs.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "标题");
        await title.InvokeAsync(() => title.Find("input").Input("自己填的标题"));
        File.Move(path, path + ".old");
        await File.WriteAllTextAsync(path, "完全不同的另一首");

        await SubmitAsync();
        Dialogs.WaitForAssertion(() => Assert.Contains("这个位置的文件和填写时不一样了，没有入库。填写的内容都还在，请核对还是不是这部作品，是的话再提交一次。",
            Dialogs.FindAll(".mud-alert").Select(a => a.TextContent.Trim())));
        Assert.Equal("自己填的标题", title.Instance.Value);
        async Task<int> CountAsync()
        {
            await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
            return await db.Medias.CountAsync(m => m.Title == "自己填的标题" && m.Source!.FullPath == path);
        }
        Assert.Equal(0, await CountAsync());

        await Task.Delay(1100); // 说明刚出来，紧接着的一下不算看过
        await SubmitAsync();
        await adding.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, await CountAsync());
        Assert.StartsWith("/media/", new Uri(Services.GetRequiredService<BunitNavigationManager>().Uri).AbsolutePath);
    }
}
