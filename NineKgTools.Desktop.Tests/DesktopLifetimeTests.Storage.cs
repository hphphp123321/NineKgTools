using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Web.Tests;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 来源所在的存储没有答复。
public partial class DesktopLifetimeTests
{
    [Fact]
    public Task SilentStorage_DoesNotFreezeTheWatchFolderPage()
    {
        var storage = new SilentStorage();
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var (nas, local) = (Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName, Directory.CreateDirectory(Path.Combine(folder, "本机")).FullName);
            root.GetRequiredService<Config>().Source.WatchFolders = [nas, local];
            Assert.True(await root.GetRequiredService<MonitorService>().StartAsync(nas, "watch", null, isReady: false));
            storage.Folder = nas;
            var page = root.GetRequiredService<WatchFoldersViewModel>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await page.OnEnterAsync();
            Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(400)); // 存储要 500 毫秒才算没有答复
            try
            {
                var rows = page.Folders.ToDictionary(f => f.Path);
                await WaitUntilAsync(() => rows[local].State == MonitorState.Stopped, ct); // 不等读不到的那一个
                Assert.True(rows[local].DirectoryExists);
                await WaitUntilAsync(() => rows[nas].State == MonitorState.Recovering, ct);
                Assert.Equal(("读不到，等它恢复", false), (rows[nas].StatusText, rows[nas].DirectoryExists));
                Assert.Contains("恢复后自动继续", rows[nas].StatsText);
                var limited = new WatchFolderItemViewModel(local) { State = MonitorState.Recovering, DirectoryExists = true, Problem = "监听的数量到了系统的上限" };
                Assert.Equal(("现在不能监听", "监听的数量到了系统的上限（会自动重试）"), (limited.StatusText, limited.StatsText)); // 文件夹读得到，不能说读不到

                storage.Recover();
                page.RefreshCommand.Execute(null);
                await WaitUntilAsync(() => rows[nas].DirectoryExists, ct);
                Assert.NotEqual("读不到，等它恢复", rows[nas].StatusText);
            }
            finally
            {
                storage.Recover();
                await page.OnLeaveAsync();
                await root.GetRequiredService<MonitorService>().DisposeAsync();
            }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    [Fact]
    public Task OpeningAFolderWhoseStorageWasJustLost_SaysSoWithoutFreezing()
    {
        var storage = new SilentStorage(patience: 1000);
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var nas = Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName;
            root.GetRequiredService<Config>().Source.WatchFolders = [nas];
            var page = root.GetRequiredService<WatchFoldersViewModel>();
            await page.OnEnterAsync();
            try
            {
                await WaitUntilAsync(() => page.Folders is [{ DirectoryExists: true }], ct);
                storage.Folder = nas; // 列表显示的还是断开之前的样子
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var opening = page.OpenInExplorerCommand.ExecuteAsync(page.Folders[0]);
                Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));
                await opening.WaitAsync(ct);
                Assert.Equal("没有打开：它所在的存储没有答复，请恢复连接后重试", page.StatusMessage);
            }
            finally
            {
                storage.Recover();
                await page.OnLeaveAsync();
            }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    /// <summary>拖进来的东西里有一个在断开的网络盘上。窗口不能卡住，其余的照常识别，读不到的说明原因。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DroppingItemsFromASilentStorage_DoesNotFreezeTheWindowOrTheOthers(bool several)
    {
        var storage = new SilentStorage(patience: several ? 5000 : 2000);
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var nas = Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName;
            var shelf = Directory.CreateDirectory(Path.Combine(folder, "合集")).FullName;
            var (silent, song) = (Path.Combine(nas, "作品.mp3"), Path.Combine(folder, "歌.mp3"));
            foreach (var path in new[] { silent, song, Path.Combine(shelf, "01.mp3") }) await File.WriteAllTextAsync(path, "test", ct);
            var config = root.GetRequiredService<Config>();
            config.Files.MinimumFileSize = 0;
            var dispatcher = root.GetRequiredService<DragDropDispatcher>();
            var submitted = new List<(string Path, DropTaskKind Kind)>();
            dispatcher.TaskSubmitted += (_, e) => submitted.Add((e.Path, e.Kind));
            storage.Folder = nas;
            var window = new Window { Width = 1140, Height = 840 };
            try
            {
                await WithActiveWindowAsync(window, async () =>
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var handling = dispatcher.HandleDropAsync(several ? [silent, song, shelf] : [silent]);
                    Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(1)); // 放下之后马上回到界面
                    if (several)
                    {
                        var (asking, question) = await WaitForAsync<NineKgConfirmDialog>(window, handling, ct);
                        Assert.Contains("拖入的 3 个项目", ((NineKgConfirmDialogContext)question.DataContext!).Message);
                        PressPrimary(asking);
                        await WaitUntilAsync(() => submitted.Count == 2, ct);
                        Assert.InRange(clock.Elapsed, TimeSpan.Zero, storage.PatientLimit); // 没有等没有答复的那一个
                        Assert.False(handling.IsCompleted);
                        await WaitUntilAsync(() => !asking.IsHitTestVisible || !window.GetVisualDescendants().Contains(asking), ct);
                    }
                    var (dialog, view) = await WaitForAsync<NineKgConfirmDialog>(window, handling, ct);
                    Assert.Equal((several ? "作品.mp3：" : "") + "它所在的存储没有答复，请恢复连接后重试。", ((NineKgConfirmDialogContext)view.DataContext!).Message);
                    dialog.Hide();
                    Assert.True(await handling.WaitAsync(ct));
                });
                Assert.Equal(several ? [(shelf, DropTaskKind.BatchFolder), (song, DropTaskKind.SingleFile)] : [], submitted.OrderBy(s => s.Kind == DropTaskKind.SingleFile));
                Assert.DoesNotContain(shelf, config.Source.WatchFolders);
            }
            finally { storage.Recover(); }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    [Fact]
    public Task DroppingManyFilesFromASilentStorage_DoesNotOccupyAThreadForEach()
    {
        var storage = new SilentStorage(patience: 3000);
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var nas = storage.Folder = Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName;
            var paths = Enumerable.Range(0, 1000).Select(i => Path.Combine(nas, $"{i}.mp3")).ToArray();
            static int CountThreads()
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                return process.Threads.Count;
            }
            var window = new Window { Width = 1140, Height = 840 };
            try
            {
                await WithActiveWindowAsync(window, async () =>
                {
                    var before = CountThreads();
                    var handling = root.GetRequiredService<DragDropDispatcher>().HandleDropAsync(paths);
                    var (asking, _) = await WaitForAsync<NineKgConfirmDialog>(window, handling, ct);
                    Assert.InRange(CountThreads() - before, -100, 100);
                    asking.Hide();
                    await handling.WaitAsync(ct);
                });
            }
            finally { storage.Recover(); }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    [Fact]
    public Task WatchFolderAddedWhileItsStorageIsSilent_IsKeptAndWatchedOnceItAnswers()
    {
        var storage = new SilentStorage();
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var nas = Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName;
            var config = root.GetRequiredService<ConfigStore>().ConfigPath;
            Directory.CreateDirectory(Path.GetDirectoryName(config)!);
            var page = root.GetRequiredService<WatchFoldersViewModel>();
            var monitors = root.GetRequiredService<MonitorService>();
            var window = new Window { Width = 1140, Height = 840 };
            await page.OnEnterAsync();
            try
            {
                await WithActiveWindowAsync(window, async () =>
                {
                    Picker.Install(window, nas);
                    storage.Folder = nas;
                    await page.AddFolderCommand.ExecuteAsync(null).WaitAsync(ct);
                });
                Assert.Equal("已加入监视，但现在读不到这个文件夹，恢复连接后会自动扫描并开始监视。", page.StatusMessage);
                Assert.Equal([nas], page.Folders.Select(f => f.Path));
                Assert.Contains(nas, File.ReadAllText(config));
                Assert.True(monitors.GetStatus(nas)!.IsRecovering);
                storage.Recover();
                await WaitUntilAsync(() => monitors.GetStatus(nas) is { IsRecovering: false }, ct);
            }
            finally
            {
                storage.Recover();
                await page.OnLeaveAsync();
                await monitors.DisposeAsync();
            }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    /// <summary>配置文件写不进去时，页面、实际的监视和配置文件都保持原样，修好之后原样再来一次就行。</summary>
    [Fact]
    public Task WatchFolderChangeThatCannotBeWritten_ChangesNothing() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var (store, monitors, tasks) = (root.GetRequiredService<ConfigStore>(), root.GetRequiredService<MonitorService>(), root.GetRequiredService<TaskMetadataStore>());
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            var (first, second) = (Directory.CreateDirectory(Path.Combine(folder, "第一个")).FullName, Directory.CreateDirectory(Path.Combine(folder, "第二个")).FullName);
            var page = root.GetRequiredService<WatchFoldersViewModel>();
            var window = new Window { Width = 1140, Height = 840 };
            void Check(params string[] expected)
            {
                Assert.Equal(expected, page.Folders.Select(f => f.Path));
                Assert.Equal(expected, store.Current.Source.WatchFolders);
                Assert.Equal(expected.Order(), monitors.GetStatuses().Select(s => s.FolderPath).Order());
                Assert.Equal(expected, new[] { first, second }.Where(File.ReadAllText(store.ConfigPath).Contains));
            }
            async Task AddAsync(string path)
            {
                Picker.Install(window, path);
                await page.AddFolderCommand.ExecuteAsync(null).WaitAsync(ct);
            }
            async Task RemoveAsync(string path)
            {
                var removing = page.RemoveCommand.ExecuteAsync(page.Folders.Single(f => f.Path == path));
                var (asking, _) = await WaitForAsync<NineKgConfirmDialog>(window, removing, ct);
                PressPrimary(asking);
                await removing.WaitAsync(ct);
                await WaitUntilAsync(() => !window.GetVisualDescendants().Contains(asking), ct);
            }
            await page.OnEnterAsync();
            try
            {
                await WithActiveWindowAsync(window, async () =>
                {
                    await AddAsync(first);
                    Check(first);

                    File.SetAttributes(store.ConfigPath, FileAttributes.ReadOnly);
                    await AddAsync(second);
                    Assert.Equal("没有加入监视：没能写进配置文件，请检查配置目录能否写入，再试一次", page.StatusMessage);
                    Check(first);
                    await RemoveAsync(first);
                    Assert.Equal("没有移除，仍然在监视：没能写进配置文件，请检查配置目录能否写入，再试一次", page.StatusMessage);
                    Check(first);
                    // 拖进来加入监视的也一样
                    var dropping = root.GetRequiredService<DragDropDispatcher>().HandleDropAsync([second]);
                    var (choosing, choice) = await WaitForAsync<DragDropFolderActionDialog>(window, dropping, ct);
                    choice.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("action-card")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitUntilAsync(() => !window.GetVisualDescendants().Contains(choosing), ct);
                    var (telling, notice) = await WaitForAsync<NineKgConfirmDialog>(window, dropping, ct);
                    Assert.Equal("没有加入监视：没能写进配置文件，请检查配置目录能否写入，再试一次。", ((NineKgConfirmDialogContext)notice.DataContext!).Message);
                    telling.Hide();
                    await dropping.WaitAsync(ct);
                    Check(first);
                    // 没有移除成的仍然收得到新放进去的
                    await File.WriteAllTextAsync(Path.Combine(first, "新放进去的.mp3"), "test", ct);
                    using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                        while (!tasks.GetActiveTaskIds().Any(id => tasks.Find(id)!.Task.TaskName == "识别: 新放进去的.mp3")) await Task.Delay(50, stop.Token);

                    // 修好之后，别的设置保存时不会带上刚才没有做成的
                    File.SetAttributes(store.ConfigPath, FileAttributes.Normal);
                    await store.SaveAsync(ct);
                    Check(first);
                    await AddAsync(second);
                    Check(first, second);
                    await RemoveAsync(first);
                    Check(second);
                });
            }
            finally
            {
                await page.OnLeaveAsync();
                await monitors.DisposeAsync();
            }
        });

    /// <summary>
    /// 选的和监视着的只有大小写不一样，要看磁盘才知道是不是同一个。正好读不到时，页面、首次引导和拖进来的都说明原因，什么都不加。恢复之后，同一个的说已经有了，另一个的照常加入。
    /// </summary>
    [Fact]
    public Task FolderSpelledLikeAWatchedOne_IsComparedOnTheDisk()
    {
        var storage = new SilentStorage(patience: 5000);
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var (store, monitors) = (root.GetRequiredService<ConfigStore>(), root.GetRequiredService<MonitorService>());
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            var (watched, other) = (Directory.CreateDirectory(Path.Combine(folder, "Some shelf")).FullName, Directory.CreateDirectory(Path.Combine(folder, "SOME SHELF")).FullName);
            var isAnother = Directory.GetDirectories(folder).Contains(other);
            if (isAnother) Directory.Delete(watched); // 两个都列得出来的，不用看就知道不是同一个
            var listed = watched + Path.DirectorySeparatorChar; // 直接改配置文件时常常带着
            store.Current.Source.WatchFolders = [listed];
            var reason = $"“{other}”和已经在用的“{watched}”只有大小写不一样，现在读不到，看不出是不是同一个文件夹。请检查存储有没有接上、有没有访问权限，再试一次。";
            var page = root.GetRequiredService<WatchFoldersViewModel>();
            var wizard = new FirstRunWizardContext(store, root.GetRequiredService<ScopedOperation<FilesService>>(), root.GetRequiredService<WatchFolderService>(), folder);
            var window = new Window { Width = 1140, Height = 840 };
            await page.OnEnterAsync();
            try
            {
                await WithActiveWindowAsync(window, async () =>
                {
                    Picker.Install(window, other);
                    storage.Touching = path => { if (path == other) throw new IOException("读到一半断开"); };
                    await page.AddFolderCommand.ExecuteAsync(null).WaitAsync(ct);
                    Assert.Equal("没有加入监视：" + reason, page.StatusMessage);
                    await wizard.TryAddWatchFolderAsync(other);
                    Assert.Equal("没有添加：" + reason, wizard.Error);
                    Assert.Equal([listed], store.Current.Source.WatchFolders);

                    storage.Touching = null;
                    await page.AddFolderCommand.ExecuteAsync(null).WaitAsync(ct);
                });
                Assert.Equal(isAnother ? [listed, other] : [listed], store.Current.Source.WatchFolders);
                Assert.Equal(isAnother ? [listed, other] : [listed], page.Folders.Select(f => f.Path));
                if (isAnother) Assert.StartsWith("已加入监视：SOME SHELF", page.StatusMessage);
                else Assert.Equal("该路径已在监视列表中", page.StatusMessage);
            }
            finally
            {
                await page.OnLeaveAsync();
                await monitors.DisposeAsync();
            }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    /// <summary>首次引导里没能保存的要留在这里说明，不能关掉之后就没有了。</summary>
    [Fact]
    public Task FirstRunChoicesThatCannotBeWritten_AreExplained() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var (store, monitors) = (root.GetRequiredService<ConfigStore>(), root.GetRequiredService<MonitorService>());
            Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
            await store.SaveAsync(ct);
            var media = Directory.CreateDirectory(Path.Combine(folder, "作品")).FullName;
            var wizard = new FirstRunWizardContext(store, root.GetRequiredService<ScopedOperation<FilesService>>(), root.GetRequiredService<WatchFolderService>(), folder);
            var closed = 0;
            wizard.RequestClose += () => closed++;
            wizard.BangumiApiKey = "虚构的令牌";
            File.SetAttributes(store.ConfigPath, FileAttributes.ReadOnly);
            await wizard.TryAddWatchFolderAsync(media);
            Assert.StartsWith("没有添加：没能写进配置文件", wizard.Error);
            Assert.Equal((0, 0, 0), (wizard.WatchFolders.Count, store.Current.Source.WatchFolders.Count, monitors.GetStatuses().Count));
            await wizard.FinishCommand.ExecuteAsync(null);
            Assert.StartsWith("没有保存访问令牌：没能写进配置文件", wizard.Error);
            Assert.Equal((0, "", false), (closed, store.Current.Website.Bangumi.ApiKey ?? "", store.Current.Website.Bangumi.Enable));

            File.SetAttributes(store.ConfigPath, FileAttributes.Normal);
            await wizard.TryAddWatchFolderAsync(media);
            Assert.Equal([media], wizard.WatchFolders);
            Assert.Single(monitors.GetStatuses());
            await wizard.FinishCommand.ExecuteAsync(null);
            Assert.Equal((1, null), (closed, wizard.Error));
            var saved = await File.ReadAllTextAsync(store.ConfigPath, ct);
            Assert.All(new[] { media, "虚构的令牌" }, text => Assert.Contains(text, saved));
            await monitors.DisposeAsync();
        });

    [Fact]
    public Task PendingSizes_AreShownForTheOthersWhileOneStorageIsSilent()
    {
        var storage = new SilentStorage();
        return RunDesktopAsync(async (root, folder, ct) =>
        {
            var nas = Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName;
            var paths = new[] { Path.Combine(nas, "作品.mp3"), Path.Combine(folder, "歌.mp3") };
            foreach (var path in paths)
            {
                await File.WriteAllTextAsync(path, "12345", ct);
                await root.GetRequiredService<ScopedOperation<SourceService>>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource { FullPath = path, EntryFilePath = path }));
            }
            storage.Folder = nas;
            var page = root.GetRequiredService<PendingMediaViewModel>();
            try
            {
                await page.OnEnterAsync();
                var rows = page.PendingIdentifyItems.Where(row => paths.Contains(row.FullPath)).ToDictionary(row => row.FullPath);
                await WaitUntilAsync(() => rows.Values.All(row => row.SizeText != null), ct);
                Assert.Equal(["", "5 B"], paths.Select(path => rows[path].SizeText));
            }
            finally
            {
                storage.Recover();
                await page.OnLeaveAsync();
            }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });
    }

    /// <summary>没有给出宿主窗口的对话框在当前窗口里显示，要登记过的窗口才找得到。</summary>
    private static async Task WithActiveWindowAsync(Window window, Func<Task> exercise)
    {
        FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
        static FieldInfo[] FieldsOf(Type type) => type.GetFields(BindingFlags.NonPublic | BindingFlags.Instance);
        var lifetime = new ClassicDesktopStyleApplicationLifetime { MainWindow = window };
        FieldsOf(lifetime.GetType()).Select(f => f.GetValue(lifetime)).OfType<ICollection<Window>>().Single().Add(window);
        var registered = FieldsOf(typeof(Application)).Single(f => f.FieldType == typeof(IApplicationLifetime));
        var before = registered.GetValue(Application.Current);
        registered.SetValue(Application.Current, lifetime);
        window.Show();
        window.Activate();
        try { await exercise(); }
        finally
        {
            registered.SetValue(Application.Current, before);
            window.Close();
        }
    }

    /// <summary>把系统的选择框换成直接返回一个文件或者文件夹。</summary>
    public class Picker : DispatchProxy
    {
        private string _path = "";
        private Task _until = Task.CompletedTask;

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IStorageProvider.OpenFilePickerAsync) => PickAsync([PickedItem.For<IStorageFile>(_path)]),
            nameof(IStorageProvider.OpenFolderPickerAsync) => Task.FromResult<IReadOnlyList<IStorageFolder>>([PickedItem.For<IStorageFolder>(_path)]),
            nameof(IStorageProvider.TryGetFolderFromPathAsync) => Task.FromResult<IStorageFolder?>(null),
            _ => throw new NotSupportedException(method.Name)
        };

        private async Task<IReadOnlyList<IStorageFile>> PickAsync(IReadOnlyList<IStorageFile> files)
        {
            await _until;
            return files;
        }

        /// <param name="until">用户挑到什么时候。</param>
        public static void Install(Window window, string path, Task? until = null)
        {
            var provider = Create<IStorageProvider, Picker>();
            (((Picker)(object)provider)._path, ((Picker)(object)provider)._until) = (path, until ?? Task.CompletedTask);
            typeof(TopLevel).GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Single(f => f.FieldType == typeof(IStorageProvider)).SetValue(window, provider);
        }
    }

    public class PickedItem : DispatchProxy
    {
        private string _path = "";

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == "get_Path" ? new Uri(_path) : null;

        public static T For<T>(string path) where T : class, IStorageItem
        {
            var item = Create<T, PickedItem>();
            ((PickedItem)(object)item)._path = path;
            return item;
        }
    }

    /// <summary>两部互相关联的作品，来源各是一个文件夹。在独立窗口里打开第一部。</summary>
    private Task RunWithEntriesAsync(SilentStorage storage, Func<ServiceProvider, Window, MediaDetailViewModel, string, CancellationToken, Task> exercise) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var nas = Directory.CreateDirectory(Path.Combine(folder, "nas")).FullName;
            await using (var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct))
            {
                foreach (var media in await db.Medias.Include(m => m.Source).Where(m => m.Id <= 2).ToListAsync(ct))
                    media.Source = new MediaSource { FullPath = media.Id == 1 ? nas : folder, IsFolder = true, Identified = true, InDatabase = true };
                await db.SaveChangesAsync(ct);
            }
            await root.GetRequiredService<ScopedOperation<MediaService>>().RunAsync(s => s.UpdateRelatedMediasAsync(1, [2], []));
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
            await WaitUntilAsync(() => page.RelatedMedias.Count == 1 && !page.IsLoading, ct);
            try { await WithActiveWindowAsync(window, () => exercise(root, window, page, nas, ct)); }
            finally { storage.Recover(); }
        }, services =>
        {
            services.RemoveAll<StorageProbe>();
            services.AddSingleton<StorageProbe>(storage);
        });

    private static async Task<string?> ReadEntryAsync(ServiceProvider root, int media, CancellationToken ct)
    {
        await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
        return await db.MediaSources.Where(s => s.MediaBase!.Id == media).Select(s => s.EntryFilePath).SingleAsync(ct);
    }

    [Fact]
    public Task EntryChosenForOneWork_IsNotWrittenToTheNextOne()
    {
        var storage = new SilentStorage();
        return RunWithEntriesAsync(storage, async (root, window, page, nas, ct) =>
        {
            Picker.Install(window, Path.Combine(nas, "game.exe"));
            storage.Folder = nas; // 选择框要等它答复才出来
            var choosing = page.SetEntryFileCommand.ExecuteAsync(null);
            await page.OpenRelatedMediaCommand.ExecuteAsync(page.RelatedMedias.Single()); // 等的时候点开了第二部
            await choosing.WaitAsync(ct);
            Assert.Equal((null, null), (await ReadEntryAsync(root, 1, ct), await ReadEntryAsync(root, 2, ct)));
            Assert.Null(page.EntryFilePath);
        });
    }

    [Theory]
    [InlineData("silent")] // 一直没有答复
    [InlineData("cancelled")] // 等的时候取消了编辑，图片随后才读到
    [InlineData("slow")] // 过了一会儿读到了
    public Task PosterOnASilentStorage_IsOnlyAppliedToTheSameEdit(string kind)
    {
        var storage = new SilentStorage(patience: 1500);
        return RunWithEntriesAsync(storage, async (root, window, page, nas, ct) =>
        {
            var path = Path.Combine(nas, "封面.png");
            await File.WriteAllBytesAsync(path, TinyPicture, ct);
            Picker.Install(window, path);
            page.EnterEditCommand.Execute(null);
            Assert.True(page.IsEditMode);
            storage.Folder = nas;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var changing = page.ChangePosterCommand.ExecuteAsync(null);
            Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(700)); // 窗口没有跟着等
            if (kind == "cancelled") await page.CancelEditCommand.ExecuteAsync(null);
            if (kind != "silent") storage.Recover();
            await changing.WaitAsync(ct);
            Assert.Equal(kind == "silent" ? "封面更换失败，请稍后重试。" : null, page.SaveError);
            Assert.Equal(kind == "slow", page.Cover?.PixelSize == new PixelSize(1, 1)); // 选的是一张 1×1 的图片
        });
    }

    /// <summary>1×1 的图片。</summary>
    private static readonly byte[] TinyPicture = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    /// <summary>创作者和社团的详情页，编辑的做法相同。</summary>
    private static async Task<(dynamic Page, int Id)> OpenPersonAsync(ServiceProvider root, bool isCreator, CancellationToken ct)
    {
        await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
        var id = await (isCreator ? db.Creators.Select(c => c.Id) : db.Circles.Select(c => c.Id)).FirstAsync(ct);
        dynamic page = isCreator ? root.GetRequiredService<CreatorsViewModel>() : root.GetRequiredService<CirclesViewModel>();
        await (Task)page.OpenDetailByIdAsync(id);
        return (page, id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AvatarPickedInACancelledEdit_IsNotPutIntoTheNextOne(bool isCreator)
    {
        var storage = new SilentStorage(patience: 8000);
        return RunWithEntriesAsync(storage, async (root, window, _, nas, ct) =>
        {
            await File.WriteAllBytesAsync(Path.Combine(nas, "头像.png"), TinyPicture, ct);
            Picker.Install(window, Path.Combine(nas, "头像.png"));
            var (page, _) = await OpenPersonAsync(root, isCreator, ct);
            storage.Folder = nas;
            page.EnterDetailEditCommand.Execute(null);
            Task changing = page.ChangeAvatarCommand.ExecuteAsync(null);
            Assert.NotNull((string?)page.UnsavedChanges); // 还没有读完，这时离开同样要问
            page.CancelDetailEditCommand.Execute(null);
            page.EnterDetailEditCommand.Execute(null);
            Assert.Null((string?)page.UnsavedChanges);
            storage.Recover();
            await changing.WaitAsync(ct);
            Assert.Null((string?)page.UnsavedChanges);
        });
    }

    /// <summary>用户选完图片不等它读完就保存：读到的一起保存，读不到的先说明，不能悄悄丢掉。</summary>
    [Theory]
    [InlineData("creator", true)]
    [InlineData("creator", false)]
    [InlineData("circle", true)]
    [InlineData("circle", false)]
    [InlineData("poster", true)]
    [InlineData("poster", false)]
    [InlineData("pictures", true)]
    [InlineData("pictures", false)]
    public Task PictureStillBeingReadWhenSaving_IsSavedTooOrExplained(string kind, bool arrives)
    {
        var storage = new SilentStorage(patience: 2000);
        return RunWithEntriesAsync(storage, async (root, window, media, nas, ct) =>
        {
            await File.WriteAllBytesAsync(Path.Combine(nas, "图.png"), TinyPicture, ct);
            Picker.Install(window, Path.Combine(nas, "图.png"));
            var isPerson = kind is "creator" or "circle";
            var (page, id) = isPerson ? await OpenPersonAsync(root, kind == "creator", ct) : (media, 1);
            var hash = Convert.ToBase64String(SHA256.HashData(TinyPicture));
            async Task<bool> IsSavedAsync()
            {
                await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
                var contents = kind switch
                {
                    "creator" => db.Creators.Where(c => c.Id == (int)id).Select(c => c.Avatar!),
                    "circle" => db.Circles.Where(c => c.Id == (int)id).Select(c => c.Avatar!),
                    "poster" => db.Medias.Where(m => m.Id == (int)id).Select(m => m.Poster!),
                    _ => db.Medias.Where(m => m.Id == (int)id).SelectMany(m => m.Pictures)
                };
                return await contents.AnyAsync(image => image.Hash == hash, ct);
            }
            string? Error() => isPerson ? page.DetailSaveError : page.SaveError;
            bool IsEditing() => isPerson ? page.IsDetailEditMode : page.IsEditMode;
            Task SaveAsync() => isPerson ? page.SaveDetailCommand.ExecuteAsync(null) : page.SaveCommand.ExecuteAsync(null);

            if (isPerson) page.EnterDetailEditCommand.Execute(null); else page.EnterEditCommand.Execute(null);
            Assert.False(await IsSavedAsync());
            storage.Folder = nas;
            Task picking = isPerson ? page.ChangeAvatarCommand.ExecuteAsync(null)
                : kind == "poster" ? page.ChangePosterCommand.ExecuteAsync(null) : page.AddPictureCommand.ExecuteAsync(null);
            var saving = SaveAsync();
            await Task.Delay(200, ct);
            Assert.False(saving.IsCompleted);
            if (arrives) storage.Recover();
            await Task.WhenAll(picking, saving).WaitAsync(ct);
            Assert.Equal(arrives, await IsSavedAsync());
            Assert.Equal(!arrives, IsEditing());
            Assert.Equal(arrives ? null : kind switch
            {
                "poster" => "封面更换失败，请稍后重试。",
                "pictures" => "没有添加 图.png：读不到图片，请检查它所在的存储后重新选择。",
                _ => "头像加载失败，请稍后重试。"
            }, Error());
            if (arrives) return;
            await SaveAsync().WaitAsync(ct); // 不换了，直接保存
            Assert.Equal((false, null), (IsEditing(), Error()));
        });
    }

    /// <summary>
    /// 两部作品各有一个启动程序，运行之后把自己是哪一部写进 started。窗口打开了第一部。
    /// </summary>
    /// <param name="otherEntry">第二部的启动程序叫什么，不带扩展名。第一部的叫 game。</param>
    private Task RunWithGamesAsync(string otherEntry, SilentStorage storage, Func<ServiceProvider, Window, MediaDetailViewModel, string, CancellationToken, Task> exercise) =>
        RunWithEntriesAsync(storage, async (root, window, page, nas, ct) =>
        {
            var (extension, started) = (OperatingSystem.IsWindows() ? ".cmd" : ".sh", Path.Combine(nas, "started"));
            foreach (var (id, folder, name) in new[] { (1, "mine", "game"), (2, "other", otherEntry) })
            {
                var path = Directory.CreateDirectory(Path.Combine(nas, folder)).FullName;
                var entry = Path.Combine(path, name + extension);
                await File.WriteAllTextAsync(entry, OperatingSystem.IsWindows() ? $"@echo {folder}>\"{started}\"" : $"#!/bin/sh\necho {folder} > '{started}'\n", ct);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var seen = await root.GetRequiredService<StorageProbe>().SeeAsync(path, ct);
                await using (var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct))
                    await db.MediaSources.Where(s => s.MediaBase!.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.FullPath, path).SetProperty(s => s.FileKey, seen), ct);
                await root.GetRequiredService<ScopedOperation<SourceService>>().RunAsync(async s =>
                    await s.SetEntryFileAsync((await s.GetDetailsAsync((await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(id))!.Draft.Source!.Id))!, entry));
            }
            page.RequestOpenDetail(1);
            await page.OnEnterAsync();
            await WaitUntilAsync(() => page.FilePath == Path.Combine(nas, "mine"), ct);
            await exercise(root, window, page, nas, ct);
        });

    /// <summary>同上，窗口打开之后两个文件夹互换了名字，窗口上还是原来的位置。</summary>
    private Task RunWithSwappedGamesAsync(string otherEntry, Func<ServiceProvider, Window, MediaDetailViewModel, string, CancellationToken, Task> exercise) =>
        RunWithGamesAsync(otherEntry, new SilentStorage(patience: 1500), (root, window, page, nas, ct) =>
        {
            SwapGames(nas);
            return exercise(root, window, page, nas, ct);
        });

    private static void SwapGames(string nas)
    {
        foreach (var (from, to) in new[] { ("mine", "temp"), ("other", "mine"), ("temp", "other") }) Directory.Move(Path.Combine(nas, from), Path.Combine(nas, to));
    }

    /// <summary>点的时候入口不在，核对到一半才出现，却是另一部的。不管是在哪一步，都不能启动它，再点一次说得出是谁的。放回来之后照常启动。</summary>
    [Fact]
    public Task EntryThatAppearsWhileItIsBeingOpened_IsNotStartedForTheOtherWork()
    {
        var storage = new SilentStorage(patience: 20000);
        return RunWithGamesAsync("game", storage, async (_, _, page, nas, ct) =>
        {
            var (entry, started) = (page.EntryFilePath!, Path.Combine(nas, "started"));
            var (its, away) = (Path.Combine(nas, "other", Path.GetFileName(entry)), Path.Combine(nas, "away"));
            Task OpenAsync() => page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct);
            for (var step = 1; ; step++)
            {
                File.Move(entry, away);
                var visits = 0;
                storage.Touching = path => { if (path == entry && Interlocked.Increment(ref visits) == step) File.Move(its, entry); };
                await OpenAsync();
                storage.Touching = null;
                Assert.StartsWith("没有打开：", page.SaveError);
                if (page.SaveError!.Contains("找不到入口文件")) // 核对完了都没有出现
                {
                    Assert.True(step > 2);
                    return;
                }
                await OpenAsync();
                Assert.StartsWith("没有打开：入口文件现在是“", page.SaveError);
                await Task.Delay(300, ct);
                Assert.False(File.Exists(started));
                File.Move(entry, its);
                File.Move(away, entry);
                await OpenAsync();
                Assert.Null(page.SaveError);
                await WaitUntilAsync(() => File.Exists(started) && new FileInfo(started).Length > 0, ct);
                await Task.Delay(100, ct);
                Assert.Equal("mine", (await File.ReadAllTextAsync(started, ct)).Trim());
                File.Delete(started);
            }
        });
    }

    /// <summary>
    /// 点了打开，正在核对或者等磁盘的时候，两个文件夹互换了名字，后台把记录也对了过来，或者在另一个窗口里改选了入口。
    /// 不管等在哪一步，都不能启动原来那个位置上的，那里现在是另一部的程序。
    /// </summary>
    [Theory]
    [InlineData("folders swapped")]
    [InlineData("folders swapped, records not moved yet")] // 后台还没有来得及把记录对过来
    [InlineData("entry chosen again")]
    public Task WorkThatChangesWhileItIsBeingOpened_IsNotStartedFromItsOldPlace(string change)
    {
        var storage = new SilentStorage(patience: 20000);
        return RunWithGamesAsync("game", storage, async (root, _, page, nas, ct) =>
        {
            var sources = root.GetRequiredService<ScopedOperation<SourceService>>();
            var (started, name) = (Path.Combine(nas, "started"), Path.GetFileName(page.EntryFilePath)!);
            var (mine, other) = (Path.Combine(nas, "mine", name), Path.Combine(nas, "mine", "other-" + name));
            await File.WriteAllTextAsync(other, "另外选的", ct);
            async Task<string?> OpenAsync()
            {
                File.Delete(started);
                await page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct);
                if (page.SaveError != null) return page.SaveError;
                await WaitUntilAsync(() => File.Exists(started) && new FileInfo(started).Length > 0, ct);
                await Task.Delay(100, ct);
                return (await File.ReadAllTextAsync(started, ct)).Trim();
            }

            // 第一次访问入口时停下，改完再继续。下一轮在第二次访问时停，直到打开了都没有再停下
            for (var stop = 1; ; stop++)
            {
                var (visits, reached, proceed) = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
                var entry = page.EntryFilePath!;
                storage.Touching = path =>
                {
                    if (path != entry || Interlocked.Increment(ref visits) != stop) return;
                    reached.SetResult();
                    proceed.Wait(CancellationToken.None);
                };
                var opening = OpenAsync();
                if (await Task.WhenAny(opening, reached.Task) == opening)
                {
                    Assert.Equal("mine", await opening);
                    Assert.True(stop > 1);
                    return;
                }
                if (change.StartsWith("folders")) SwapGames(nas);
                if (change == "folders swapped")
                {
                    await root.GetRequiredService<ScopedOperation<UnnoticedRenames>>().RunAsync(s => s.FollowAsync(nas, _ => false, ct));
                }
                else if (change == "entry chosen again") await sources.RunAsync(async s =>
                {
                    var source = (await s.GetDetailsAsync((await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(1))!.Draft.Source!.Id))!;
                    await s.SetEntryFileAsync(source, other);
                });
                proceed.Set();
                if (change.EndsWith("not moved yet"))
                {
                    Assert.Matches("^没有打开：(这个位置上现在是“.+”的文件|核对的时候文件又变过，请再打开一次。)", await opening);
                    await Task.Delay(300, ct);
                    Assert.False(File.Exists(started));
                    SwapGames(nas); // 换回来，下一轮接着试
                    continue;
                }
                Assert.Equal("没有打开：它的位置或者入口刚刚变过，这里已经换成现在的。请核对之后再打开一次。", await opening);
                await Task.Delay(300, ct);
                Assert.False(File.Exists(started));
                Assert.Equal(change == "folders swapped" ? Path.Combine(nas, stop % 2 == 1 ? "other" : "mine", name) : other, page.EntryFilePath); // 换成了现在的
                if (change == "folders swapped") continue;

                await sources.RunAsync(async s => // 选回来，下一轮接着试
                {
                    var source = (await s.GetDetailsAsync((await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(1))!.Draft.Source!.Id))!;
                    await s.SetEntryFileAsync(source, mine);
                });
                page.RequestOpenDetail(1);
                await page.OnEnterAsync();
                await WaitUntilAsync(() => page.EntryFilePath == mine, ct);
            }
        });
    }

    [Theory]
    [InlineData("game")]
    [InlineData("start")] // 另一部的启动程序不叫这个名字。不能只说找不到，请用户重新选择，那样会把它的程序记成这一部的入口
    public Task EntryThatNowBelongsToAnotherWork_IsExplainedInsteadOfOpened(string otherEntry) =>
        RunWithSwappedGamesAsync(otherEntry, async (root, _, page, nas, ct) =>
        {
            var title = (await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(2))!.Draft.Title;
            await page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.StartsWith($"没有打开：这个位置上现在是“{title}”的文件", page.SaveError);
            await Task.Delay(500, ct);
            Assert.False(File.Exists(Path.Combine(nas, "started")));
        });

    [Fact]
    public Task WindowOpenedBeforeTheRecordsWereMoved_NeverStartsTheOtherWork() =>
        RunWithSwappedGamesAsync("game", async (root, _, page, nas, ct) =>
        {
            // 后台已经把两部的记录都对了过来，窗口上还是原来的位置
            var (started, entry) = (Path.Combine(nas, "started"), Path.GetFileName(page.EntryFilePath)!);
            await root.GetRequiredService<ScopedOperation<UnnoticedRenames>>().RunAsync(s => s.FollowAsync(nas, _ => false, ct));
            await page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.Equal("没有打开：它的位置或者入口刚刚变过，这里已经换成现在的。请核对之后再打开一次。", page.SaveError);
            Assert.Equal((Path.Combine(nas, "other"), Path.Combine(nas, "other", entry)), (page.FilePath, page.EntryFilePath));
            await Task.Delay(500, ct);
            Assert.False(File.Exists(started));

            await page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.Null(page.SaveError);
            await WaitUntilAsync(() => File.Exists(started) && new FileInfo(started).Length > 0, ct);
            await Task.Delay(100, ct);
            Assert.Equal("mine", (await File.ReadAllTextAsync(started, ct)).Trim());
        });

    /// <summary>选择入口的对话框还开着，后台把记录对了过来，窗口上的位置也换成了现在的。挑好的却是原来那个位置上的，那里现在是另一部的程序。</summary>
    [Fact]
    public Task EntryPickedBeforeTheRecordsWereMoved_IsNotSaved() =>
        RunWithSwappedGamesAsync("game", async (root, window, page, nas, ct) =>
        {
            var (picked, entry) = (new TaskCompletionSource(), Path.GetFileName(page.EntryFilePath)!);
            Picker.Install(window, Path.Combine(nas, "mine", entry), picked.Task);
            var picking = page.SetEntryFileCommand.ExecuteAsync(null);
            await Task.Delay(200, ct);
            Assert.False(picking.IsCompleted);
            await root.GetRequiredService<ScopedOperation<UnnoticedRenames>>().RunAsync(s => s.FollowAsync(nas, _ => false, ct));
            await page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct); // 窗口上的换成了现在的
            Assert.Equal(Path.Combine(nas, "other"), page.FilePath);
            picked.SetResult();
            await picking.WaitAsync(ct);
            Assert.Equal("来源入口已变更，请刷新后重试。", page.SaveError);
            Assert.Equal(Path.Combine(nas, "other", entry), await ReadEntryAsync(root, 1, ct));
        });

    [Fact]
    public Task ReasonForNotOpeningTheEntry_IsGoneOnceItIsSolved()
    {
        var storage = new SilentStorage(patience: 1500);
        return RunWithEntriesAsync(storage, async (root, window, page, nas, ct) =>
        {
            var entry = Path.Combine(nas, OperatingSystem.IsWindows() ? "game.cmd" : "game.sh");
            Picker.Install(window, entry);
            await page.SetEntryFileCommand.ExecuteAsync(null);
            Assert.Equal(entry, await ReadEntryAsync(root, 1, ct));
            await page.OpenEntryFileCommand.ExecuteAsync(null);
            Assert.Contains("找不到入口文件", page.SaveError);
            await page.SetEntryFileCommand.ExecuteAsync(null); // 按提示重新选择
            Assert.Null(page.SaveError);

            storage.Folder = nas;
            var opening = page.OpenEntryFileCommand.ExecuteAsync(null);
            await Task.Delay(700, ct); // 休眠的硬盘要等一会儿才转起来，比只看状态时等得久
            Assert.False(opening.IsCompleted);
            await opening.WaitAsync(ct);
            Assert.Contains("没有答复", page.SaveError);

            storage.Recover();
            await File.WriteAllTextAsync(entry, OperatingSystem.IsWindows() ? "@exit" : "#!/bin/sh\n", ct);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(entry, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await page.OpenEntryFileCommand.ExecuteAsync(null).WaitAsync(ct); // 真的打开了
            Assert.Null(page.SaveError);
        });
    }
}
