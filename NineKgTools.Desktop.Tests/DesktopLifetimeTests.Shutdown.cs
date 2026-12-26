using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Pages;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExitWhileCommitting_WaitsForCommitOrKeepsEditorOnFailure(bool fail)
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var manager = root.GetRequiredService<WindowManager>();
            var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            async Task<string> ReadTitleAsync()
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                return await db.Medias.Where(m => m.Id == 1).Select(m => m.Title).SingleAsync(ct);
            }

            var window = manager.OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                var previous = await ReadTitleAsync();
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "退出前的修改";
                pause.Armed = true;
                var save = page.SaveCommand.ExecuteAsync(null);
                await pause.Entered.Task.WaitAsync(ct);

                var exits = 0;
                var exit = shutdown.ExitAsync(() => exits++);
                Assert.False(await shutdown.ExitAsync(() => exits++));
                Assert.False(exit.IsCompleted);
                Assert.Equal(0, exits);
                Assert.Equal(previous, await ReadTitleAsync());
                Assert.True(window.IsVisible);
                if (fail) pause.Release.TrySetException(new IOException("测试提交失败"));
                else pause.Release.TrySetResult();

                await save.WaitAsync(ct);
                Assert.Equal(!fail, await exit.WaitAsync(ct));
                if (fail)
                {
                    Assert.Equal(0, exits);
                    Assert.True(page.IsEditMode);
                    Assert.NotNull(page.SaveError);
                    Assert.Equal(previous, await ReadTitleAsync());
                    pause.Armed = false;
                    await page.SaveCommand.ExecuteAsync(null);
                    Assert.True(await shutdown.ExitAsync(() => exits++));
                }
                Assert.Null(page.SaveError);
                Assert.Equal(1, exits);
                Assert.Equal("退出前的修改", await ReadTitleAsync());
            }
            finally
            {
                pause.Release.TrySetResult();
                manager.CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause),
            ServiceLifetime.Singleton));
    }

    /// <summary>这些设置没有保存按钮，停手半秒才写盘。</summary>
    [Theory]
    [InlineData("settings")]
    [InlineData("websites")]
    [InlineData("preferences")]
    [InlineData("settings", true)] // 退出之前正在写别的设置，窗口还开着，又改了这一项
    [InlineData("websites", true)]
    [InlineData("preferences", true)]
    public Task SettingChangedRightBeforeExit_IsWritten(string kind, bool isWriting = false) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var store = root.GetRequiredService<ConfigStore>();
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            var preferences = root.GetRequiredService<DesktopPreferences>();
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            shutdown.BeforeExit = root.GetRequiredService<AutoSave>().FlushAsync;
            shutdown.CountSettings = () => preferences.Choices;
            var (file, expected, atExit) = (store.ConfigPath, "retry_count: 9", "");
            Task<bool>? exit = null;
            var writing = new TaskCompletionSource();
            if (isWriting)
            {
                var write = shutdown.BeforeExit;
                shutdown.BeforeExit = async () =>
                {
                    var isWritten = await write();
                    await writing.Task;
                    return isWritten;
                };
                exit = shutdown.ExitAsync(() => atExit = File.ReadAllText(file));
                await Task.Delay(100, ct);
            }
            if (kind == "settings")
            {
                var page = root.GetRequiredService<SettingsViewModel>();
                (page.RetryCount, page.RetryCount) = (8, 9);
            }
            else if (kind == "websites")
            {
                root.GetRequiredService<WebsitesViewModel>().BangumiApiKey = "虚构的密钥";
                expected = "虚构的密钥";
            }
            else
            {
                preferences.SetUseGlassBackground(true);
                (file, expected) = (Path.Combine(folder, "desktop-preferences.json"), "\"UseGlassBackground\": true");
            }
            writing.SetResult();
            Assert.True(await (exit ?? shutdown.ExitAsync(() => atExit = File.ReadAllText(file))).WaitAsync(ct));
            Assert.Contains(expected, atExit);
        });

    /// <summary>写不进去时不能就这么退出：用户还没有看到说明，下次启动又变回原来的。</summary>
    [Theory]
    [InlineData("settings", "at exit")]
    [InlineData("websites", "at exit")]
    [InlineData("preferences", "at exit")]
    [InlineData("settings", "earlier")] // 早就没有写成，过了一会儿才退出
    [InlineData("preferences", "earlier")]
    [InlineData("settings", "given up")] // 用户决定放弃
    [InlineData("preferences", "given up")]
    public Task SettingThatCannotBeWritten_KeepsTheAppOpenUntilItIsWrittenOrGivenUp(string kind, string when) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var store = root.GetRequiredService<ConfigStore>();
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            var (shutdown, autoSave) = (root.GetRequiredService<DesktopShutdown>(), root.GetRequiredService<AutoSave>());
            var preferences = root.GetRequiredService<DesktopPreferences>();
            shutdown.BeforeExit = autoSave.FlushAsync;
            var (file, expected) = (store.ConfigPath, kind == "settings" ? "retry_count: 9" : "虚构的密钥");
            if (kind == "preferences")
            {
                (file, expected) = (Path.Combine(folder, "desktop-preferences.json"), "\"UseGlassBackground\": true");
                Directory.CreateDirectory(file); // 测试可能以 root 运行，只读拦不住它
                preferences.RequestSave(isChoice: false); // 只有窗口的位置没有写进去的话，不用问
                Assert.True(await shutdown.ExitAsync(() => { }).WaitAsync(ct));
            }
            else File.SetAttributes(file, FileAttributes.ReadOnly);

            Assert.Null(autoSave.Problem);
            if (kind == "settings") root.GetRequiredService<SettingsViewModel>().RetryCount = 9;
            else if (kind == "websites") root.GetRequiredService<WebsitesViewModel>().BangumiApiKey = expected;
            else preferences.SetUseGlassBackground(true);
            if (when == "earlier") await WaitUntilAsync(() => autoSave.Problem != null, ct);

            var (exits, asked) = (0, 0);
            if (when != "at exit") shutdown.ConfirmLosingSettings = () =>
            {
                asked++;
                return Task.FromResult(when == "given up");
            };
            Assert.Equal(when == "given up", await shutdown.ExitAsync(() => exits++).WaitAsync(ct));
            Assert.Equal((when == "given up" ? 1 : 0, when == "at exit" ? 0 : 1), (exits, asked));
            if (when == "given up")
            {
                if (kind != "preferences") File.SetAttributes(file, FileAttributes.Normal); // Windows 上只读的删不掉
                return;
            }
            await WaitUntilAsync(() => autoSave.Problem != null, ct);

            // 修好之后直接退出，先写好再走
            if (kind == "preferences") Directory.Delete(file);
            else File.SetAttributes(file, FileAttributes.Normal);
            var atExit = "";
            Assert.True(await shutdown.ExitAsync(() => atExit = File.ReadAllText(file)).WaitAsync(ct));
            Assert.Contains(expected, atExit);
            await WaitUntilAsync(() => autoSave.Problem == null, ct);
        });

    /// <summary>
    /// 数据目录所在的存储一直没有答复，写不完也报不出错。窗口不能跟着停住，用户说了不要这些改动就能退出，不会一直等着，也不会反复地问。
    /// </summary>
    [Theory]
    [InlineData("settings", false)]
    [InlineData("settings", true)] // 过了一会儿才退出，后台已经在写了
    [InlineData("preferences", false)]
    [InlineData("preferences", true)]
    public Task SettingOnASilentStorage_CanBeGivenUp(string kind, bool isWriting) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var (shutdown, autoSave, store, preferences) = (root.GetRequiredService<DesktopShutdown>(), root.GetRequiredService<AutoSave>(), root.GetRequiredService<ConfigStore>(), root.GetRequiredService<DesktopPreferences>());
            using var answer = new ManualResetEventSlim();
            var writing = new TaskCompletionSource();
            store.Writing = preferences.Writing = () =>
            {
                writing.TrySetResult();
                answer.Wait(TimeSpan.FromSeconds(20)); // 打开文件的调用不返回
            };
            var (exits, asked) = (0, 0);
            shutdown.WriteLimit = TimeSpan.FromSeconds(1);
            (shutdown.BeforeExit, shutdown.CountSettings) = (autoSave.FlushAsync, () => preferences.Choices);
            shutdown.ConfirmLosingSettings = () =>
            {
                asked++;
                return Task.FromResult(true);
            };
            // 界面的线程上每隔一会儿就执行一次，看最久停了多长时间
            var (longest, last) = (TimeSpan.Zero, Stopwatch.GetTimestamp());
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Normal, (_, _) =>
            {
                if (Stopwatch.GetElapsedTime(last) is var gap && gap > longest) longest = gap;
                last = Stopwatch.GetTimestamp();
            });
            timer.Start();
            try
            {
                if (kind == "settings") root.GetRequiredService<SettingsViewModel>().RetryCount = 9;
                else preferences.SetUseGlassBackground(true);
                if (isWriting) await writing.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.True(await shutdown.ExitAsync(() => exits++).WaitAsync(TimeSpan.FromSeconds(10), ct));
                await Task.Delay(100, ct);
                Assert.Equal((1, 1), (exits, asked));
                Assert.InRange(longest, TimeSpan.Zero, TimeSpan.FromSeconds(1));
            }
            finally
            {
                timer.Stop();
                answer.Set();
            }
        });

    /// <summary>第一次的写入卡了很久，后面又改了一次，排在它后面。第一次的写好了，不能当作都写好了，这时退出，后一次的改动就丢了。</summary>
    [Fact]
    public Task ChangeWaitingBehindASlowWrite_IsStillWrittenBeforeExit() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var (shutdown, autoSave, store) = (root.GetRequiredService<DesktopShutdown>(), root.GetRequiredService<AutoSave>(), root.GetRequiredService<ConfigStore>());
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            var (writes, first, second) = (0, new ManualResetEventSlim(), new ManualResetEventSlim());
            store.Writing = () => (Interlocked.Increment(ref writes) == 1 ? first : second).Wait(TimeSpan.FromSeconds(20));
            shutdown.WriteLimit = TimeSpan.FromSeconds(1);
            var page = root.GetRequiredService<SettingsViewModel>();
            page.RetryCount = 8;
            await WaitUntilAsync(() => autoSave.Problem != null, ct); // 等够了，说明没有写成
            page.RetryCount = 9;
            await Task.Delay(1000, ct); // 停手半秒之后也开始写，排在第一次的后面
            first.Set();
            await WaitUntilAsync(() => writes == 2, ct);
            Assert.Contains("retry_count: 8", File.ReadAllText(store.ConfigPath));
            await Task.Delay(100, ct);
            Assert.NotNull(autoSave.Problem);
            var exit = autoSave.FlushAsync();
            second.Set();
            Assert.True(await exit.WaitAsync(ct));
            Assert.Contains("retry_count: 9", File.ReadAllText(store.ConfigPath));
            await WaitUntilAsync(() => autoSave.Problem == null, ct);
        });

    /// <summary>说明旁边可以再保存一次，离开页面再回来还在。系统要求退出时，也要先问还没有写进去的设置。</summary>
    [Theory]
    [InlineData("settings")]
    [InlineData("websites")]
    [InlineData("theme")] // 界面偏好在另一个文件里
    public Task SettingThatCouldNotBeWritten_CanBeSavedAgainOnThePage(string kind) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var store = root.GetRequiredService<ConfigStore>();
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            var file = kind == "theme" ? Path.Combine(folder, "desktop-preferences.json") : store.ConfigPath;
            if (kind == "theme") Directory.CreateDirectory(file);
            else File.SetAttributes(file, FileAttributes.ReadOnly);
            var windows = new List<Window>();
            Button Open()
            {
                Control view = kind == "websites" ? new WebsitesPage { DataContext = root.GetRequiredService<WebsitesViewModel>() } : new SettingsPage { DataContext = root.GetRequiredService<SettingsViewModel>() };
                windows.Add(new Window { Width = 1140, Height = 780, Content = view });
                windows[^1].Show();
                return windows[^1].GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "再保存一次");
            }
            try
            {
                var again = Open();
                var page = ((Control)windows[0].Content!).DataContext;
                Assert.False(again.IsEffectivelyVisible);
                if (page is WebsitesViewModel websites) websites.BangumiPreferChineseTitle ^= true;
                else if (kind == "theme") ((SettingsViewModel)page!).SelectThemeCommand.Execute("Dark");
                else ((SettingsViewModel)page!).RetryCount = 9;
                await WaitUntilAsync(() => again.IsEffectivelyVisible, ct);
                var problem = kind == "theme" ? "没有保存：没能写进数据目录，请检查它能否写入，再试一次" : "没有保存：没能写进配置文件，请检查配置目录能否写入，再试一次";
                Assert.Contains(problem, TextsIn(windows[0]));

                var asked = new TaskCompletionSource();
                Assert.True(AskToExit(root, () => asked.SetResult()));
                await asked.Task.WaitAsync(ct);

                // 每次打开都是新的页面，改过的值却还是没有写进去的那个
                again = Open();
                await WaitUntilAsync(() => again.IsEffectivelyVisible, ct);
                Assert.Contains(problem, TextsIn(windows[1]));
                if (kind == "theme") Directory.Delete(file);
                else File.SetAttributes(file, FileAttributes.Normal);
                again.Command!.Execute(null);
                await WaitUntilAsync(() => !again.IsEffectivelyVisible, ct);
                Assert.Contains(TextsIn(windows[1]), text => text.StartsWith("已保存"));
                Assert.DoesNotContain(problem, TextsIn(windows[0]));
                Assert.Contains(kind switch
                {
                    "websites" => "prefer_chinese_title: " + store.Current.Website.Bangumi.PreferChineseTitle.ToString().ToLowerInvariant(),
                    "theme" => "\"Theme\": \"Dark\"",
                    _ => "retry_count: 9"
                }, File.ReadAllText(file));
            }
            finally { windows.ForEach(window => window.Close()); }
        });

    /// <summary>修好之后加了一个监视文件夹，没有写成的设置也一起写进去了。不能还说没有保存，也不能拦着注销和关机。</summary>
    [Fact]
    public Task SettingWrittenLaterInAnotherWay_IsNoLongerAProblem() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var (store, autoSave) = (root.GetRequiredService<ConfigStore>(), root.GetRequiredService<AutoSave>());
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            File.SetAttributes(store.ConfigPath, FileAttributes.ReadOnly);
            root.GetRequiredService<SettingsViewModel>().RetryCount = 9;
            await WaitUntilAsync(() => autoSave.Problem != null, ct);
            File.SetAttributes(store.ConfigPath, FileAttributes.Normal);
            await root.GetRequiredService<WatchFolderService>().AddAsync(folder, ct);
            Assert.Contains("retry_count: 9", File.ReadAllText(store.ConfigPath));
            await WaitUntilAsync(() => autoSave.Problem == null, ct);
            Assert.False(AskToExit(root, () => Assert.Fail("都写好了，没有什么要问的")));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 写不进去的话，主题、关闭窗口时怎么做，下次启动又变回原来的，不能不说一声
    public Task PreferenceChangedRightBeforeTheSystemAsksToExit_IsWrittenOrAskedAbout(bool writable) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var file = Path.Combine(folder, "desktop-preferences.json");
            if (!writable) Directory.CreateDirectory(file);
            root.GetRequiredService<SettingsViewModel>().SelectThemeCommand.Execute("Dark");
            var asked = new TaskCompletionSource();
            Assert.Equal(!writable, AskToExit(root, () => asked.SetResult())); // 没有别的在保存，不拖住注销和关机
            if (writable) Assert.Contains("\"Theme\": \"Dark\"", File.ReadAllText(file));
            else await asked.Task.WaitAsync(ct);
        });

    /// <summary>作品改了一半，系统要注销、关机。</summary>
    [Theory]
    [InlineData(true, false)] // 在独立的窗口里改，选择继续编辑
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public Task UnsavedEditWhenTheSystemAsksToExit_IsAskedAbout(bool inWindow, bool discard) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var (manager, navigation, shutdown) = (root.GetRequiredService<WindowManager>(), root.GetRequiredService<NavigationService>(), root.GetRequiredService<DesktopShutdown>());
            var main = new Window { Width = 1140, Height = 780 };
            main.Show();
            var lifetime = Attach(shutdown);
            shutdown.ConfirmExit = () => manager.CanExitAsync(main);
            shutdown.FindUnsaved = manager.FindUnsaved;
            shutdown.BeforeExit = root.GetRequiredService<AutoSave>().FlushAsync;
            try
            {
                Window window = main;
                if (inWindow) window = manager.OpenMediaDetail(1);
                else await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(1));
                var page = Assert.IsType<MediaDetailViewModel>(inWindow ? window.DataContext : navigation.CurrentPage);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                page.EnterEditCommand.Execute(null);
                var original = page.MediaTitle;
                Assert.False(lifetime.AskToExit()); // 只是打开了编辑，没有改过

                page.MediaTitle = "改了一半的标题";
                Assert.True(lifetime.AskToExit());
                var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                Assert.True(lifetime.AskToExit()); // 用户还没有回答，系统又问了一次
                await Task.Delay(100, ct);
                Assert.Equal(0, lifetime.Exits);
                asking.Single().Hide(discard ? FAContentDialogResult.Primary : FAContentDialogResult.None);
                if (discard)
                {
                    await WaitUntilAsync(() => lifetime.Exits == 1, ct);
                    Assert.Equal(original, await TitleAsync(root));
                    return;
                }
                await WaitUntilAsync(() => !asking.Any(), ct);
                await Task.Delay(100, ct);
                Assert.Equal((0, true, "改了一半的标题"), (lifetime.Exits, page.IsEditMode, page.MediaTitle));
                await page.SaveCommand.ExecuteAsync(null);
                Assert.Equal("改了一半的标题", await TitleAsync(root));
                Assert.False(lifetime.AskToExit()); // 保存好了，没有什么要问的
            }
            finally
            {
                manager.CloseAll();
                main.Close();
            }
        });

    /// <summary>已经问过、正在写设置的时候，窗口照常可用，用户又改了作品。</summary>
    [Theory]
    [InlineData(true, false)] // 在独立的窗口里改，问的时候什么都没有改过。选择留下
    [InlineData(true, false, true)]
    [InlineData(false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true)] // 问的时候已经改过，用户说不要了，之后又接着改
    [InlineData(false, true)]
    [InlineData(true, true, true, false)] // 之后没有再改作品，不用又问一遍
    public Task EditsMadeWhileTheSettingsAreWritten_AreAskedAbout(bool inWindow, bool wasEdited, bool discard = false, bool editsAgain = true) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var (manager, navigation, shutdown) = (root.GetRequiredService<WindowManager>(), root.GetRequiredService<NavigationService>(), root.GetRequiredService<DesktopShutdown>());
            var main = new Window { Width = 1140, Height = 780 };
            main.Show();
            var (writing, written, settings) = (new TaskCompletionSource(), new TaskCompletionSource(), 0);
            (shutdown.ConfirmExit, shutdown.FindUnsaved, shutdown.CountSettings) = (() => manager.CanExitAsync(main), manager.FindUnsaved, () => settings);
            shutdown.BeforeExit = async () =>
            {
                writing.TrySetResult();
                await written.Task.WaitAsync(ct);
                return true;
            };
            try
            {
                Window window = main;
                if (inWindow) window = manager.OpenMediaDetail(1);
                else await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(1));
                var page = Assert.IsType<MediaDetailViewModel>(inWindow ? window.DataContext : navigation.CurrentPage);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                async Task<(string, string?)> StoredAsync() => (await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(1))!.Draft is var saved ? (saved.Title, saved.SummaryTranslated) : default;
                var original = await StoredAsync();
                page.EnterEditCommand.Execute(null);
                if (wasEdited) page.MediaTitle = "问之前改的标题";

                var exits = 0;
                var exit = shutdown.ExitAsync(() => exits++);
                var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                async Task AnswerAsync(FAContentDialogResult answer)
                {
                    await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                    asking.Single().Hide(answer);
                    await WaitUntilAsync(() => !asking.Any(), ct);
                }
                if (wasEdited) await AnswerAsync(FAContentDialogResult.Primary);
                await writing.Task.WaitAsync(ct);
                if (editsAgain) page.EditingSummaryTranslated = "写设置的时候写的译文"; // 标题没有再变，光看标题看不出来
                else settings++; // 只是又换了一个设置，要再写一次，但不用再问作品
                written.SetResult();
                if (editsAgain)
                {
                    await WaitUntilAsync(() => asking.Any(), ct);
                    Assert.Equal(0, exits);
                    await AnswerAsync(discard ? FAContentDialogResult.Primary : FAContentDialogResult.None);
                }
                Assert.Equal(discard, await exit.WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.Equal((discard ? 1 : 0, original), (exits, await StoredAsync()));
                if (discard) return;
                Assert.Equal((true, "写设置的时候写的译文"), (page.IsEditMode, page.EditingSummaryTranslated));
                await page.SaveCommand.ExecuteAsync(null);
                Assert.True(await shutdown.ExitAsync(() => exits++).WaitAsync(ct));
                Assert.Equal((1, (wasEdited ? "问之前改的标题" : original.Item1, "写设置的时候写的译文")), (exits, await StoredAsync()));
            }
            finally
            {
                manager.CloseAll();
                main.Close();
            }
        });

    /// <summary>退出前的询问只挡着一个窗口。用户没有理它，去另一个窗口里改了别的作品，回来才说不要了。</summary>
    [Fact]
    public Task EditMadeInAnotherWindowWhileAsking_IsAskedAboutToo() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var (manager, shutdown) = (root.GetRequiredService<WindowManager>(), root.GetRequiredService<DesktopShutdown>());
            var main = new Window { Width = 1140, Height = 780 };
            main.Show();
            (shutdown.ConfirmExit, shutdown.FindUnsaved) = (() => manager.CanExitAsync(main), manager.FindUnsaved);
            try
            {
                var (first, second) = (manager.OpenMediaDetail(1), manager.OpenMediaDetail(2));
                var (one, other) = (Assert.IsType<MediaDetailViewModel>(first.DataContext), Assert.IsType<MediaDetailViewModel>(second.DataContext));
                foreach (var page in new[] { one, other })
                {
                    await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                    page.EnterEditCommand.Execute(null);
                }
                one.MediaTitle = "第一部";
                var exits = 0;
                var exit = shutdown.ExitAsync(() => exits++);
                var asking = first.GetVisualDescendants().OfType<FAContentDialog>();
                await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                Assert.Contains(TextsIn(asking.Single()), text => text.Contains("“第一部”的修改"));
                other.MediaTitle = "第二部";
                asking.Single().Hide(FAContentDialogResult.Primary);
                await WaitUntilAsync(() => asking.Any(d => TextsIn(d).Any(text => text.Contains("“第一部”、“第二部”的修改"))), ct);
                Assert.Equal(0, exits);
                await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                asking.Single().Hide(FAContentDialogResult.None);
                Assert.False(await exit.WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.Equal((0, "第一部", "第二部"), (exits, one.MediaTitle, other.MediaTitle));
            }
            finally
            {
                manager.CloseAll();
                main.Close();
            }
        });

    /// <summary>不能让系统一直等着，也不能当作已经写好：先取消这一次，写好了自己退出，写不好再问用户。</summary>
    [Theory]
    [InlineData("written")]
    [InlineData("failed")]
    [InlineData("silent")] // 数据目录所在的存储一直没有答复
    public Task SettingsStillBeingWrittenWhenTheSystemAsksToExit_AreWaitedFor(string what) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var (lifetime, asked) = (Attach(shutdown), 0);
            shutdown.WriteLimit = TimeSpan.FromSeconds(3);
            shutdown.BeforeExit = async () =>
            {
                await Task.Delay(what == "silent" ? Timeout.Infinite : 2500, ct);
                return what == "written";
            };
            shutdown.ConfirmLosingSettings = () =>
            {
                asked++;
                return Task.FromResult(false);
            };
            Assert.True(lifetime.AskToExit());
            Assert.Equal((0, 0), (lifetime.Exits, asked));
            await WaitUntilAsync(() => lifetime.Exits + asked > 0, ct);
            Assert.Equal(what == "written" ? (1, 0) : (0, 1), (lifetime.Exits, asked));
        });

    /// <summary>平时关掉主窗是收进托盘。系统要关机时还这么做的话，系统会说这个应用阻止关机。</summary>
    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, false)]
    [InlineData(WindowCloseReason.OSShutdown, true)]
    [InlineData(WindowCloseReason.ApplicationShutdown, true)]
    public Task MainWindow_OnlyHidesWhenTheUserClosesIt(WindowCloseReason reason, bool closes) =>
        RunDesktopAsync((root, _, _) =>
        {
            var preferences = root.GetRequiredService<DesktopPreferences>();
            preferences.TrayHintShown = true;
            var (window, closed) = (new Window(), false);
            window.Closed += (_, _) => closed = true;
            App.AttachCloseAction(window, preferences, root.GetRequiredService<DesktopShutdown>());
            window.Show();
            typeof(Window).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [reason, false, false]);
            Assert.Equal((closes, false), (closed, window.IsVisible));
            return Task.CompletedTask;
        });

    [Fact]
    public Task RerunningTheWizardThatCannotBeRemembered_SaysSo() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var file = Path.Combine(folder, "desktop-preferences.json");
            Directory.CreateDirectory(file);
            var page = root.GetRequiredService<SettingsViewModel>();
            await page.RerunOnboardingCommand.ExecuteAsync(null);
            Assert.Equal("没有重置：没能写进数据目录，请检查它能否写入，再试一次", page.UpdateCheckStatus);
            var asked = new TaskCompletionSource();
            Assert.True(AskToExit(root, () => asked.SetResult()));
            await asked.Task.WaitAsync(ct);
            Directory.Delete(file);
            await page.RerunOnboardingCommand.ExecuteAsync(null);
            Assert.Equal("已重置 · 下次启动重新引导", page.UpdateCheckStatus);
        });

    /// <summary>注销、关机或者 macOS 的退出菜单。用户选择留在应用里。</summary>
    /// <param name="asked">设置写不进去，问用户的时候执行。</param>
    /// <returns>是不是拦了下来。</returns>
    private static bool AskToExit(IServiceProvider root, Action asked)
    {
        var shutdown = root.GetRequiredService<DesktopShutdown>();
        shutdown.BeforeExit = root.GetRequiredService<AutoSave>().FlushAsync;
        shutdown.ConfirmLosingSettings = () =>
        {
            asked();
            return Task.FromResult(false);
        };
        return Attach(shutdown).AskToExit();
    }

    private static LifetimeStub Attach(DesktopShutdown shutdown)
    {
        var lifetime = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, LifetimeStub>();
        shutdown.Attach(lifetime);
        return (LifetimeStub)(object)lifetime;
    }

    /// <summary>只是打开看看，什么都没有改。离开时选择框先失去数据，不能把空值当成用户的选择写进配置。</summary>
    [Fact]
    public Task VisitingTheSettingsAndWebsites_ChangesNothing() =>
        RunDesktopAsync((root, _, ct) => InMainWindowAsync(root, async (window, navigation) =>
        {
            var store = root.GetRequiredService<ConfigStore>();
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            var before = File.ReadAllText(store.ConfigPath);
            foreach (var page in new[] { typeof(SettingsViewModel), typeof(WebsitesViewModel), typeof(FavoritesViewModel) })
            {
                await navigation.NavigateToAsync(page);
                await Task.Delay(400, ct); // 切换页面有动画
            }
            await Task.Delay(1000, ct); // 停手半秒才写
            Assert.Equal(before, File.ReadAllText(store.ConfigPath));

            await navigation.NavigateBackAsync(); // 还是刚才的页面，选过的还在
            await Task.Delay(400, ct);
            var chosen = window.GetVisualDescendants().OfType<ComboBox>().Select(box => box.SelectedItem).ToArray();
            Assert.Contains(chosen, item => item is SteamLanguageOption { Code: "schinese" });
            Assert.Contains(chosen, item => item is SteamCountryOption { Code: "us" });
        }));

    /// <summary>只记下谁在等退出的通知，还有退出过几次。</summary>
    public class LifetimeStub : DispatchProxy
    {
        private EventHandler<ShutdownRequestedEventArgs>? _requested;

        public int Exits { get; private set; }

        /// <summary>系统要注销、关机。</summary>
        /// <returns>是不是拦了下来。</returns>
        public bool AskToExit()
        {
            var request = new ShutdownRequestedEventArgs();
            _requested!(this, request);
            return request.Cancel;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "add_ShutdownRequested") _requested += (EventHandler<ShutdownRequestedEventArgs>)args![0]!;
            else if (method?.Name == "Shutdown") Exits++;
            return null;
        }
    }

    [Fact]
    public Task PartialBatchFailure_CancelsThePendingExit() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var batch = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = shutdown.SaveAsync(() => batch.Task, failed => failed == 0);
            var exit = shutdown.ExitAsync(() => throw new InvalidOperationException("批量入库失败时必须留在应用中"));
            batch.SetResult(1);
            Assert.Equal(1, await pending.WaitAsync(ct));
            Assert.False(await exit.WaitAsync(ct));
            Assert.True(await shutdown.ExitAsync(() => { }));
        });

    [Fact]
    public Task ExitWaitsForEveryWrite_IncludingOnesStartedMeanwhile() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = shutdown.SaveAsync(() => first.Task);
            var b = shutdown.SaveAsync(() => second.Task);
            var exited = false;
            var exit = shutdown.ExitAsync(() => exited = true);
            var third = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var c = shutdown.SaveAsync(() => third.Task); // 窗口还开着，用户又保存了一次
            first.SetResult(1);
            Assert.Equal(1, await a.WaitAsync(ct));
            second.SetResult(2);
            Assert.Equal(2, await b.WaitAsync(ct));
            Assert.False(exit.IsCompleted);
            Assert.False(exited);
            third.SetResult(3);
            Assert.Equal(3, await c.WaitAsync(ct));
            Assert.True(await exit.WaitAsync(ct));
            Assert.True(exited);
        });

    /// <summary>写好之后 AI 服务一直没有答复，用户点了退出，窗口还开着，又接着改。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EditsMadeWhileExitIsWaiting_AreNotLost(bool saved) =>
        RunWhileIndexingAsync(async (root, index, ct) =>
        {
            var (manager, shutdown) = (root.GetRequiredService<WindowManager>(), root.GetRequiredService<DesktopShutdown>());
            var main = new Window { Width = 1140, Height = 780 };
            main.Show();
            shutdown.ConfirmExit = () => manager.CanExitAsync(main);
            try
            {
                var window = manager.OpenMediaDetail(1);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "退出前保存的标题";
                index.Armed = true;
                await page.SaveCommand.ExecuteAsync(null);
                await index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var exits = 0;
                var exit = shutdown.ExitAsync(() => exits++);

                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "等待期间接着改的标题";
                if (saved) await page.SaveCommand.ExecuteAsync(null); // 照常能保存
                Assert.Null(page.SaveError);
                Assert.Equal(0, exits);
                index.Release.TrySetException(new HttpRequestException("offline"));
                if (!saved)
                {
                    var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                    await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                    asking.Single().Hide(FAContentDialogResult.Primary);
                }
                Assert.True(await exit.WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.Equal((1, saved ? "等待期间接着改的标题" : "退出前保存的标题"), (exits, await TitleAsync(root)));
            }
            finally { main.Close(); }
        });
}
