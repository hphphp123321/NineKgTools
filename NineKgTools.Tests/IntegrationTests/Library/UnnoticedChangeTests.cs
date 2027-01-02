using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 系统没有通知的变化：网络盘上别的电脑做的，或者监听失效了。每隔几秒把第一层实际有什么和知道的比一遍，自己发现。
/// 这里别的电脑做的改动用替身模拟：文件其实早就在了，先不让看见，到时候再露出来，文件夹的修改时间也变一下。
/// </summary>
public sealed class UnnoticedChangeTests(ITestOutputHelper output) : RenameFixture(patience: IsMac ? 10 : 5, settle: 0.4, check: 1, output)
{
    private readonly ConcurrentDictionary<string, byte> _hidden = [];

    /// <summary>这些别的电脑还没有放进来。开始监视。</summary>
    private async Task StartWithoutAsync(params string[] names)
    {
        foreach (var name in names) _hidden[At(name)] = 0;
        _storage.AlterEntries = (_, entries) => entries.Where(path => !_hidden.ContainsKey(path));
        if (IsMac)
        {
            // 修改时间改到创建时间之前，创建时间也会跟着变，.NET 随后再改回来。监视正好在这一下看到的，就不是原来的文件夹了。所以先让它建得早一些，见 ChangeTime
            Directory.SetCreationTimeUtc(Folder, DateTime.UtcNow.AddHours(-1));
            await Task.Delay(2000); // 刚建好的，开始监听之后也会补发通知，等它过去
        }
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        await Task.Delay(3000);
    }

    private void ChangeTime() => Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddMinutes(-1));

    /// <summary>别的电脑放进来这些，拿走那些。</summary>
    private void ChangeElsewhere(string[] added, params string[] taken)
    {
        foreach (var name in added) _hidden.TryRemove(At(name), out _);
        foreach (var name in taken) _hidden[At(name)] = 0;
        ChangeTime();
    }

    private Task<MediaSource> RegisterAsync(string path) => Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path)));

    private void WriteDiscs(string album)
    {
        Write(At(album, "Disc 1", "01.mp3"), "第一碟");
        Write(At(album, "Disc 2", "01.mp3"), "第二碟");
    }

    private async Task AssertQueuedAsync(params string[] names)
    {
        await UntilAsync(() => names.All(QueuedNames().Contains));
        await Task.Delay(Settled);
        Assert.Equal(names.Order(), QueuedNames().Order());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 两边可能同时在放。这台电脑放的有通知，不能因为收到了一条就当作都知道了，系统目录之类不识别的通知也一样。
    /// 早就在那里的架子、移除过的，不能因此又提交一遍。
    /// </summary>
    [Theory]
    [InlineData("alone", null)]
    [InlineData("same time", "本机放的.mp3")] // 下一次检查之前，两边都放了
    [InlineData("same time", "@eaDir")] // 群晖给缩略图建的，不识别
    [InlineData("between checks", "本机放的.mp3")] // 检查时看到了别的电脑放的，还没有确认，这边又放了一个
    [InlineData("between checks", "@eaDir")]
    public async Task Arrival_IsNoticedWhateverThisComputerDoes(string when, string? own)
    {
        var removed = await RegisterAsync(Write(At("移除过的.mp3"), "内容"));
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        WriteDiscs("两碟专辑");
        await StartWithoutAsync("两碟专辑");
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(removed.Id));
        var looks = 0;
        var alter = _storage.AlterEntries!;
        _storage.AlterEntries = (folder, entries) =>
        {
            Interlocked.Increment(ref looks);
            return alter(folder, entries);
        };
        ChangeElsewhere(["两碟专辑"]);
        if (when == "between checks") await UntilAsync(() => Volatile.Read(ref looks) > 0);
        if (own == "@eaDir") Directory.CreateDirectory(At(own));
        else if (own != null) Write(At(own), "内容");
        await AssertQueuedAsync(own is null or "@eaDir" ? ["两碟专辑"] : ["两碟专辑", own]);
    }

    /// <summary>
    /// 没有断开过，还是那个文件夹。NFS 没有标识，往 Samba 的文件夹里放东西它的创建时间会变，里面又换了大半，这时也不能认成另一个：
    /// 放进来的两碟专辑会被当成早就在那里的架子，移除过的又会回来。
    /// </summary>
    /// <param name="identity">nothing 是监视的是哪个文件夹，系统也说不出来。</param>
    [Theory]
    [InlineData("", false)]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("nothing", false)]
    [InlineData("nothing", true)]
    [InlineData("creation time", false)]
    [InlineData("creation time", true)]
    public async Task FolderWithoutAReliableIdentity_IsStillTheSameOne(string identity, bool isAlmostEmpty)
    {
        WriteDiscs("两碟专辑");
        if (!isAlmostEmpty)
        {
            await RegisterAsync(Write(At("旧作品.mp3"), "旧的"));
            var removed = await RegisterAsync(Write(At("移除过的.mp3"), "内容"));
            await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(removed.Id));
        }
        var isChanged = false;
        _storage.HasNoRoots = identity == "nothing";
        _storage.Alter = (path, found) => identity is "none" or "nothing" ? found with { Identity = null }
            : identity == "creation time" && isChanged && path == Folder && found.Identity is { } was ? found with { Identity = Shift(was, TimeSpan.FromMinutes(5)) } : found;
        await StartWithoutAsync("两碟专辑");
        isChanged = true;
        ChangeElsewhere(["两碟专辑"], "旧作品.mp3");
        await AssertQueuedAsync("两碟专辑");
    }

    /// <summary>这台电脑放进来的正在等写完，别的电脑拿走了唯一的另一个。它不能因此没有人管。</summary>
    [Fact]
    public async Task OwnArrivalWhileAnotherComputerTakesTheRestAway_IsIdentified()
    {
        _storage.Alter = (_, found) => found with { Identity = null };
        await RegisterAsync(Write(At("旧作品.mp3"), "旧的"));
        await StartWithoutAsync();
        ChangeElsewhere([], "旧作品.mp3");
        await Task.Delay(1500);
        WriteDiscs("两碟专辑");
        await AssertQueuedAsync("两碟专辑");
    }

    /// <summary>
    /// 上次扫描什么都没有找到，等着存储接上之后再扫描一遍。别的电脑放进来的不是接上了存储：扫描不等文件写完，拷到一半就会识别。
    /// </summary>
    [Fact]
    public async Task FileStillBeingCopiedByAnotherComputer_IsNotIdentifiedYet()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("作品.mp3"), "");
        await StartWithoutAsync("作品.mp3");
        await Use<FilesService>().RunAsync(files =>
        {
            files.ScanWhenReady(Folder, null, automatic: true, afterRecovery: true);
            return Task.FromResult(true);
        });
        using var done = new CancellationTokenSource();
        var copying = Task.Run(async () =>
        {
            await using var file = new FileStream(At("作品.mp3"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            while (!done.IsCancellationRequested)
            {
                await file.WriteAsync(new byte[1000]);
                await file.FlushAsync();
                await Task.Delay(50);
            }
        });
        try
        {
            ChangeElsewhere(["作品.mp3"]);
            await Task.Delay(8000);
            Assert.Empty(QueuedNames());
            var tasks = Root.GetRequiredService<TaskMetadataStore>();
            Assert.DoesNotContain(tasks.GetActiveTaskIds(), id => tasks.Find(id)?.Task is BatchSourceIdentificationTask);
        }
        finally
        {
            await done.CancelAsync();
            await copying;
        }
        await AssertQueuedAsync("作品.mp3");
    }

    /// <summary>
    /// 别的电脑把网络盘上的两部作品互换了名字。没有通知，名字也都还在，只有文件夹的修改时间变了。记录要跟过去，不用等下次扫描。
    /// 网络盘上，这台电脑同时放了别的也一样。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Swap_IsFollowed(bool isBusy)
    {
        foreach (var name in new[] { "A", "B" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            await ImportAsync(At(name), $"作品 {name}");
        }
        _storage.IsOnNetwork = isBusy;
        await StartWithoutAsync();
        string Other(string path) => Path.GetRelativePath(Folder, path) is ['A' or 'B', ..] name ? At((name[0] == 'A' ? "B" : "A") + name[1..]) : path;
        var times = new[] { "A", "B" }.ToDictionary(name => name, name => File.GetLastWriteTimeUtc(At(name, "01.mp3")));
        foreach (var (name, other) in new[] { ("A", "B"), ("B", "A") }) File.SetLastWriteTimeUtc(Write(At(name, "01.mp3"), $"{other} 里的"), times[other]); // 里面的也换了过来
        _storage.Alter = (path, found) => found.Identity == null ? found : found with { Identity = FileIdentity.Read(Other(path)) }; // 从现在起看到的是换过的
        ChangeTime();
        if (isBusy) Write(At("本机放的.mp3"), "内容");
        await UntilRowsAsync("A = 作品 B", "B = 作品 A");
        await AssertQueuedAsync(isBusy ? ["本机放的.mp3"] : []);
    }

    /// <summary>有的文件系统上，文件夹的修改时间自己会变。不能因此隔几秒就重新监听、补扫一次，早就在那里的架子也不用又看一遍。</summary>
    [Fact]
    public async Task FolderWhoseTimeChangesByItself_IsNotScannedAllTheTime()
    {
        for (var i = 0; i < 20; i++) Write(At($"社团 {i}", "某张专辑", "01.mp3"), "架子上的");
        await StartWithoutAsync();
        var (times, looks) = (0, 0);
        _storage.Failing = path =>
        {
            if (path == Folder && new System.Diagnostics.StackTrace().ToString().Contains("Subscribe")) Interlocked.Increment(ref times);
            if (path.StartsWith(Folder + Path.DirectorySeparatorChar)) Interlocked.Increment(ref looks);
            return null;
        };
        for (var i = 1; i <= 5; i++)
        {
            Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddMinutes(-i));
            await Task.Delay(3000);
        }
        Assert.InRange(times, 0, 4); // 每次重新监听看几眼，只有一次
        Assert.Equal(0, looks);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 日文里带浊音的字有两种写法，macOS 上两种都常见，系统还当作同一个名字。通知里的和列出来的要对得上，只识别一次，也不能一直补扫。监视的文件夹自己也可能是这样的名字。
    /// </summary>
    [Theory]
    [InlineData(NormalizationForm.FormC)]
    [InlineData(NormalizationForm.FormD)]
    public async Task NamesWithVoicedMarks_AreIdentifiedOnce(NormalizationForm form)
    {
        var folder = At("がくえん".Normalize(form));
        Directory.CreateDirectory(folder);
        if (IsMac) await Task.Delay(2000);
        Assert.True(await Monitor.StartAsync(folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(folder, again: false, default);
        var isWatched = true;
        Write(Path.Combine(folder, "ぎんが.mp3".Normalize(form)), "内容");
        Write(Path.Combine(folder, "ごがつ".Normalize(form), "01.mp3"), "内容");
        await UntilAsync(() =>
        {
            isWatched &= !Monitor.GetStatus(folder)!.IsRecovering;
            return QueuedNames().Length >= 2;
        });
        await Task.Delay(Settled + TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { "ぎんが.mp3", "ごがつ" }.Order(), QueuedNames().Select(name => name.Normalize()).Order());
        Assert.True(isWatched);
        await Monitor.StopAsync(folder);
    }

    /// <summary>通知可能正在路上，要连着两次都对不上，而且是同一个，才算没有通知。</summary>
    [Fact]
    public void Change_IsOnlyUnnoticedIfNoNotificationFollows()
    {
        var watch = new Watch(Folder, WatchRoot.Read(Folder)!.Value, new TaskCompletionSource<Exception>(), _storage);
        var minutes = 0;
        void Change(bool isSameTime = false) => Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.Date.AddMinutes(isSameTime ? minutes : ++minutes));
        bool IsChanged() => SpinWait.SpinUntil(watch.IsChanged, 1000); // 刚列过一遍的要歇一会儿
        bool Look() => IsChanged() && watch.HasUnnoticedChange();
        Write(At("甲"), "早就在那里的");
        Write(At("乙"), "列的时候刚好放进来，通知先到了");
        Change();
        watch.Note(null, At("乙"));
        watch.Expect(Directory.GetLastWriteTimeUtc(Folder), [At("甲")], DateTime.UtcNow);
        Assert.False(Look());
        Assert.False(IsChanged()); // 开始时列过一遍，过一会儿又核对了一遍，不用再列了

        Write(At("丙"), "通知晚了一点才到");
        Change();
        Assert.False(Look());
        watch.Note(null, At("丙"));
        Write(At("丁"), "这时又放进来一个，通知也在路上");
        Change();
        Assert.False(Look());
        watch.Note(null, At("丁"));
        Assert.False(Look());
        Assert.False(IsChanged()); // 同一个时间核对过两遍，不用再列了

        Change();
        Assert.False(Look());
        Write(At("戊"), "没有通知，文件系统的时间只精确到一两秒，看上去没有变");
        Change(isSameTime: true);
        Assert.False(Look());
        Assert.True(Look());
        watch.Note(null, At("戊"));

        Write(At("己"), "没有通知");
        File.Move(At("甲"), At("甲 改名"));
        watch.Note(At("甲"), At("甲 改名"));
        Change();
        Assert.False(Look());
        Write(At("庚"), "收到了通知");
        watch.Note(null, At("庚"));
        Change();
        Assert.True(Look()); // 收到了别的通知，不能说明己也有
        Assert.False(watch.IsVague);

        watch = new Watch(Folder, WatchRoot.Read(Folder)!.Value, new TaskCompletionSource<Exception>(), _storage);
        watch.Expect(Directory.GetLastWriteTimeUtc(Folder), Directory.GetFileSystemEntries(Folder), DateTime.UtcNow);
        Change(); // 名字都还在，也没有通知，可能是互换了名字
        Assert.False(Look());
        Assert.True(Look());
        Assert.True(watch.IsVague);

        watch = new Watch(Folder, WatchRoot.Read(Folder)!.Value, new TaskCompletionSource<Exception>(), _storage);
        watch.Expect(Directory.GetLastWriteTimeUtc(Folder), Directory.GetFileSystemEntries(Folder), DateTime.UtcNow);
        Write(At("辛"), "刚列完就放进来了，没有通知，时间看上去没有变");
        Change(isSameTime: true);
        Assert.False(Look());
        Assert.True(Look());
    }

    /// <summary>
    /// 到什么时候为止，第一层的变化都有通知：没有变过、变了的都有通知，就一直往后走。有一个没有通知就停在它之前，重新监听的时候也接着停在那里，之后又都对得上了才往后走。
    /// 说的早了没有关系，说的比没有通知的那次改名还晚，就会把改名之后放进来的当成早就在那里的。
    /// </summary>
    [Theory]
    [InlineData("renamed")]
    [InlineData("swapped")]
    public void MomentUntilWhichNothingWasMissed_StopsBeforeTheUnnoticedChange(string what)
    {
        var minutes = 0;
        void Change() => Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.Date.AddMinutes(++minutes));
        bool Look(Watch watch)
        {
            Thread.Sleep(5);
            return SpinWait.SpinUntil(watch.IsChanged, 500) && watch.HasUnnoticedChange();
        }
        Watch Start(Watch? last, bool isRemote = false)
        {
            var watch = new Watch(Folder, WatchRoot.Read(Folder)!.Value, new TaskCompletionSource<Exception>(), _storage) { IsRemote = isRemote };
            watch.Expect(Directory.GetLastWriteTimeUtc(Folder), Directory.GetFileSystemEntries(Folder), DateTime.UtcNow);
            watch.Begin(new WatchedFolder(Folder, _storage), last);
            return watch;
        }
        foreach (var name in new[] { "甲", "乙" }) Write(At(name), name);
        Change();
        var watch = Start(null);
        var moment = watch.QuietAt;
        Assert.InRange((DateTime.UtcNow - moment!.Value).TotalSeconds, 0.9, 60); // 文件上记的时间可能早一点
        void AssertMoved(bool isLater)
        {
            Assert.Equal(isLater, watch.QuietAt > moment);
            Assert.True(watch.QuietAt >= moment);
            moment = watch.QuietAt;
        }
        Assert.False(Look(watch));
        AssertMoved(isLater: true);
        Assert.False(Look(watch)); // 没有变过
        AssertMoved(isLater: true);
        File.Move(At("甲"), At("丙"));
        watch.Note(At("甲"), At("丙"));
        Change();
        Assert.False(Look(watch));
        Assert.False(Look(watch));
        AssertMoved(isLater: true);

        if (what == "renamed") File.Move(At("乙"), At("丁"));
        else foreach (var (from, to) in new[] { ("乙", "临时"), ("丙", "乙"), ("临时", "丙") }) File.Move(At(from), At(to));
        Change();
        Assert.False(Look(watch));
        Assert.True(Look(watch));
        AssertMoved(isLater: false);
        watch = Start(watch);
        AssertMoved(isLater: false);
        Assert.False(Look(watch));
        AssertMoved(isLater: true);
        Assert.Null(Start(null, isRemote: true).QuietAt); // 网络盘上的时间是另一台电脑的
        Assert.False(_storage.IsRemote(Folder));
        Assert.True(_storage.IsRemote(@"\\NAS\媒体"));
    }
}
