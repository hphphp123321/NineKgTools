using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 记录在 Web 上或者后台入库时变了，以及操作没有成功时的说明。
public partial class DesktopLifetimeTests
{
    /// <summary>执行一个会用对话框说明结果的操作，返回对话框里的说明，然后关掉它。</summary>
    private static async Task<string> ExplainsAsync(Func<Task> act, CancellationToken ct)
    {
        var message = "";
        var window = new Window { Width = 1140, Height = 840 };
        await WithActiveWindowAsync(window, async () =>
        {
            var action = act();
            var (dialog, view) = await WaitForAsync<NineKgConfirmDialog>(window, action, ct);
            message = Assert.IsType<NineKgConfirmDialogContext>(view.DataContext).Message;
            dialog.Hide();
            await action.WaitAsync(ct);
        });
        return message;
    }

    [Theory]
    [InlineData("创作者", "这个创作者已经被删除或合并。")]
    [InlineData("社团", "这个社团已经被删除。")]
    public Task OpeningOneThatIsDeleted_IsExplained(string kind, string reason) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var service = root.GetRequiredService<ScopedOperation<CreatorService>>();
            var (creators, circles) = (root.GetRequiredService<CreatorsViewModel>(), root.GetRequiredService<CirclesViewModel>());
            await (kind == "社团" ? circles.OnEnterAsync() : creators.OnEnterAsync());
            var (creator, circle) = (creators.Items.FirstOrDefault(), circles.Items.FirstOrDefault());
            await service.RunAsync(s => kind == "社团" ? s.DeleteCircleAsync(circle!.Id) : s.DeleteCreatorAsync(creator!.Id));
            Assert.Equal(reason, await ExplainsAsync(() => kind == "社团"
                ? circles.OpenCircleDetailCommand.ExecuteAsync(circle) : creators.OpenCreatorDetailCommand.ExecuteAsync(creator), ct));
            Assert.False(kind == "社团" ? circles.ShowDetail : creators.ShowDetail);
            Assert.DoesNotContain(kind == "社团" ? circle!.Id : creator!.Id, kind == "社团" ? circles.Items.Select(i => i.Id) : creators.Items.Select(i => i.Id));
        });

    [Fact]
    public Task OpeningADeletedTagFromAWork_IsExplained() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            await root.GetRequiredService<ScopedOperation<TagService>>().RunAsync(s => s.RemoveTagAsync(new Tag { Id = 1, Name = "" }));
            var page = root.GetRequiredService<TagsViewModel>();
            page.RequestOpenDetail(1);
            Assert.Equal("这个标签已经被删除。", await ExplainsAsync(page.OnEnterAsync, ct));
            Assert.False(page.ShowTagDetail);
            Assert.NotEmpty(page.TopTags); // 回到标签列表，不是一片空白
        });

    [Fact]
    public Task DroppedFileThatIsIgnored_IsExplained() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var path = Path.Combine(folder, "作品.tmp");
            await File.WriteAllTextAsync(path, "fixture", ct);
            root.GetRequiredService<Config>().Files.IgnoredPatterns = ["*.tmp"];
            var dispatcher = root.GetRequiredService<DragDropDispatcher>();
            var queued = 0;
            dispatcher.TaskSubmitted += (_, _) => queued++;
            Assert.Equal("没有加入队列：文件名不合法或已被过滤。", await ExplainsAsync(() => dispatcher.HandleDropAsync([path]), ct));
            Assert.Equal(0, queued);
        });

    [Fact]
    public Task Mappings_AreChangedByWhatTheyAreNow() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            async Task<T> ReadAsync<T>(Func<IQueryable<TagMapping>, Task<T>> read)
            {
                await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
                return await read(db.TagMappings.OrderBy(m => m.Id));
            }
            var service = root.GetRequiredService<ScopedOperation<TagMappingService>>();
            await ReadAsync(all => all.ExecuteUpdateAsync(set => set.SetProperty(m => m.HitCount, m => m.Id <= 2 ? 0 : 5), ct));
            var page = root.GetRequiredService<TagsMappingsViewModel>();
            await page.OnEnterAsync();

            // 在 Web 上换过目标标签。这里只是停用它，不能把目标标签改回去
            var row = page.Items.Single(i => i.Id == 3);
            var target = await ReadAsync(all => all.Where(m => m.Id == 3).Select(m => m.TargetTagId).SingleAsync(ct));
            await ReadAsync(all => all.Where(m => m.Id == 3).ExecuteUpdateAsync(set => set.SetProperty(m => m.TargetTagId, target + 1), ct));
            row.IsActive = false;
            await WaitUntilAsync(() => !row.Source.IsActive, ct);
            var saved = await ReadAsync(all => all.SingleAsync(m => m.Id == 3, ct));
            Assert.Equal((target + 1, false), (saved.TargetTagId, saved.IsActive));

            // 列表打开之后，入库时用上了其中一条“从未用过”的映射。清理时留着它
            await service.RunAsync(s => s.RecordMappingHitAsync(1));
            var window = new Window { Width = 1140, Height = 840 };
            await WithActiveWindowAsync(window, async () =>
            {
                var clean = page.DeleteUnusedCommand.ExecuteAsync(null);
                (await WaitForDialogAsync(window, clean, ct)).Hide(FAContentDialogResult.Primary);
                await clean.WaitAsync(ct);
            });
            var left = await ReadAsync(all => all.Select(m => m.Id).ToListAsync(ct));
            Assert.Equal((true, false), (left.Contains(1), left.Contains(2)));

            // 已经在别处删除的，说明原因并从列表里去掉
            await service.RunAsync(s => s.DeleteMappingAsync(3));
            row = page.Items.Single(i => i.Id == 3);
            Assert.Equal("这条映射已经被删除，没有保存。", await ExplainsAsync(async () =>
            {
                row.IsActive = true;
                await WaitUntilAsync(() => page.Items.All(i => i.Id != 3), ct);
            }, ct));
        });
}
