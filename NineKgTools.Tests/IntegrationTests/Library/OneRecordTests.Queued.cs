using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>用户点了识别，还没有轮到的时候又有了变化。他点的是那时的那一个，要先找到它，再看库里的记录，见 <see cref="Trail.Asked"/>。</summary>
public sealed partial class OneRecordTests
{
    /// <summary>对话框里填了编号，策略可以还是默认的“自动”，照样会用上。换上来的不是他点的那一首，不能用在它上面，更不能直接入库。要搜的名称也一样。</summary>
    [Theory]
    [InlineData(IdentificationStrategy.Auto, false, false)]
    [InlineData(IdentificationStrategy.Auto, false, true)]
    [InlineData(IdentificationStrategy.Hybrid, false, false)]
    [InlineData(IdentificationStrategy.Auto, true, true)]
    [InlineData(IdentificationStrategy.Auto, false, true, "none")]
    public async Task FileReplacedWhileQueued_WhatTheUserFilledInIsNotUsedWithAnyStrategy(IdentificationStrategy strategy, bool isName, bool isImported, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        var options = isName ? new IdentificationOptions { Strategy = strategy, CustomIdentificationName = "用户要搜的" }
            : new() { Strategy = strategy, PreferredWebsite = Website.Definition.Name, WebsiteSpecificId = "1" };
        options.AutoAddToDatabase = isImported;
        var task = await SubmitAsync(song, options: options);
        File.Move(song, Folder + "-别处.mp3");
        await Task.Delay(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
        Write(song, "新放进来的，长得多");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Empty(await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>几首各填了编号，都在排队，这时重新编了号，或者两首互换了名字。每一首的结果都跟着它自己走，前一首的结果记到了后一首原来的名字上，后一首照样识别。</summary>
    /// <param name="isKnown">本来都在待识别列表里。</param>
    [Theory]
    [InlineData("shift", "", false)]
    [InlineData("shift", "", true)]
    [InlineData("shift", "none", true)]
    [InlineData("swap", "", true)]
    [InlineData("swap", "none", false)]
    public async Task SeveralSongsRenumberedWhileQueued_EveryResultFollows(string how, string identities, bool isKnown)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        string[] names = how == "swap" ? ["01", "02"] : ["01", "02", "03"];
        foreach (var name in names)
        {
            Write(At($"{name}.mp3"), $"第 {name} 首" + new string('x', int.Parse(name)));
            if (isKnown) await IdentifyAsync(At($"{name}.mp3"));
        }
        Write(At("说明.txt"), "这里还有别的");
        var tasks = new List<string>();
        foreach (var name in names) tasks.Add(await SubmitAsync(At($"{name}.mp3"), options: PickNumber(name)));
        if (how == "swap") Swap(At("01.mp3"), At("02.mp3"));
        else Move((At("03.mp3"), At("04.mp3")), (At("02.mp3"), At("03.mp3")), (At("01.mp3"), At("02.mp3")));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品 " + query.ExternalId, query.ExternalId!));
        foreach (var task in tasks) await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(how == "swap" ? ["01.mp3 = 作品 02", "02.mp3 = 作品 01"] : ["02.mp3 = 作品 01", "03.mp3 = 作品 02", "04.mp3 = 作品 03"], await RowsAsync());
        Assert.All(tasks, task => Assert.True(IsSuccessful(task)));
    }

    /// <summary>待识别列表里的，排队的时候改了名、移走了，监视、扫描已经把记录对了过去。原来的名字上看不到它，不是移除了，照样识别。</summary>
    /// <param name="how">
    /// followed 是记录跟到了新的名字上，moved 是跟到了别的文件夹里，retried 是站点没有答复、等着再试的时候跟过去的。
    /// undone 是记录跟过去之后文件又改了回来，记录还在那边。
    /// </param>
    /// <param name="isManual">用户指定了编号。</param>
    [Theory]
    [InlineData("followed", true)]
    [InlineData("followed", false)]
    [InlineData("followed", true, true)]
    [InlineData("moved", true)]
    [InlineData("retried", false)]
    [InlineData("undone", true)]
    [InlineData("undone", false, true)]
    public async Task KnownSourceWhoseRecordMovedOnWhileQueued_IsStillIdentified(string how, bool isManual, bool isFolder = false)
    {
        if (!CanProve) return;
        var (old, now) = isFolder ? (At("A"), At("B")) : (At("A.mp3"), how == "moved" ? At("子", "A.mp3") : At("B.mp3"));
        Write(isFolder ? At("A", "01.mp3") : old, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Write(At("子", "说明.txt"), "这里也有别的");
        await IdentifyAsync(old);
        Root.GetRequiredService<Config>().Tasks.RetryCount = 3;
        var task = await SubmitAsync(old, options: isManual ? PickNumber() : null);
        Website.RespondAsync = (_, _) => throw new TimeoutException();
        if (how == "retried") await Runner.ExecuteTaskAsync(task, null);
        await RenameAndFollowAsync(old, now);
        Assert.Equal(1, (await ReadRowAsync(now)).Id);
        if (how == "undone") MoveFolder(now, old);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        var place = how == "undone" ? old : now;
        Assert.Equal([$"{Path.GetRelativePath(Folder, place).Replace('\\', '/')} = A"], (await RowsAsync()).Where(row => !row.EndsWith("= ")));
        Assert.Equal(1, (await ReadRowAsync(place)).Id);
    }

    /// <summary>待识别列表里的，排队的时候改了名，记录还没有跟过去，扫描、监视先照新的名字识别出了候选。用户选的是哪个站点、哪个编号，后台不知道，照样识别，换掉那个候选。</summary>
    /// <param name="how">scan 是扫描了整个文件夹，monitor 是监视发现了新的名字。</param>
    /// <param name="hasPlayer">给它选过播放器，那一条不能去掉。</param>
    [Theory]
    [InlineData("scan", "", true)]
    [InlineData("scan", "", false)]
    [InlineData("scan", "none", true)]
    [InlineData("monitor", "", true)]
    [InlineData("monitor", "none", false)]
    [InlineData("monitor", "", true, true)]
    public async Task KnownSourceScannedUnderTheNewNameWhileQueued_TheUsersResultWins(string how, string identities, bool isManual, bool hasPlayer = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        await IdentifyAsync(At("A.mp3"));
        var player = Write(Folder + "-播放器.exe", "播放器");
        if (hasPlayer) await ChooseAsync(1, player);
        var task = await SubmitAsync(At("A.mp3"), options: isManual ? PickNumber() : null);
        MoveFolder(At("A.mp3"), At("B.mp3"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "自动猜的"));
        await Runner.ExecuteTaskAsync(how == "scan" ? await ScanOnceAsync(At("B.mp3")) : await SubmitDiscoveredAsync(At("B.mp3")), null);
        Assert.Contains("B.mp3 = 自动猜的", await RowsAsync());
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = 用户选的"], (await RowsAsync()).Where(row => !row.EndsWith("= ")));
        Assert.True(IsSuccessful(task));
        if (hasPlayer) Assert.Equal((1, false, player, true), await ReadEntryAsync(At("A.mp3")));
    }

    /// <summary>用户点的那一首改了名，原来的名字上放进来另一首，他先处理了那一首：填好了候选、入了库、又丢弃或者移除了。说的都不是他点的那一首，它的结果照样记在新的名字上。</summary>
    /// <param name="isKnown">点的那一首本来就在待识别列表里，用户处理的时候用的就是那一条，它归了后来放进来的。两首的长度和修改时间都一样。</param>
    [Theory]
    [InlineData("filled in", "")]
    [InlineData("filled in", "none")]
    [InlineData("imported", "")]
    [InlineData("discarded", "")]
    [InlineData("removed", "")]
    [InlineData("filled in", "", true)]
    [InlineData("filled in", "none", true)]
    [InlineData("imported", "", true)]
    [InlineData("imported", "none", true)]
    [InlineData("imported", "reused place", true)]
    [InlineData("discarded", "none", true)]
    public async Task AnotherSongHandledAtTheOldNameFirst_TheResultFollowsTheOneThatWasClicked(string what, string identities, bool isKnown = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var song = Write(At("A.mp3"), "第一首");
        Write(At("说明.txt"), "这里还有别的");
        if (isKnown) await IdentifyAsync(song);
        var task = await SubmitAsync(song, options: PickNumber());
        MoveFolder(song, At("B.mp3"));
        await Task.Delay(20);
        Write(song, isKnown ? "第二首" : "第二首，后来放进来的");
        if (isKnown) File.SetLastWriteTimeUtc(song, File.GetLastWriteTimeUtc(At("B.mp3")));
        if (what == "imported") await ImportAsync(song, "第二首");
        else await StageAsync(song, "第二首");
        if (what == "discarded") await DiscardAsync(song);
        if (what == "removed") await RemoveAsync(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(what switch { "removed" => ["B.mp3 = 用户选的"], "discarded" => ["A.mp3 = ", "B.mp3 = 用户选的"], _ => new[] { "A.mp3 = 第二首", "B.mp3 = 用户选的" } }, await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>登记的是以前叫这个名字的版本，用户换上了更好的才点的识别，排队的时候又改了名。登记的那一条跟不过来，他点的这一个照样识别。</summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("none", true)]
    public async Task NewVersionRenamedWhileQueued_IsStillIdentified(string identities, bool isManual)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var song = Write(At("A.mp3"), "以前的版本");
        Write(At("说明.txt"), "这里还有别的");
        await IdentifyAsync(song);
        await Task.Delay(20);
        File.Move(Write(Folder + "-新的.mp3", "换上来的更好的版本，长得多"), song, overwrite: true);
        var task = await SubmitAsync(song, options: isManual ? PickNumber() : null);
        MoveFolder(song, At("B.mp3"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Contains("B.mp3 = 用户选的", await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>排队的时候改过一次名，问站点的时候又改了一次。前一次还没有识别过，不算，照新的名字再识别一次。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenamedWhileQueuedAndAgainWhileAsking_TheResultFollows(bool isKnown)
    {
        if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        if (isKnown) await IdentifyAsync(At("A.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            if (File.Exists(At("B.mp3"))) MoveFolder(At("B.mp3"), At("C.mp3"));
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"));
        MoveFolder(At("A.mp3"), At("B.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["C.mp3 = A"], await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>轮到的时候别的程序正占着它，读不了内容。大小和时间都没有变，说不清不等于换过，照样识别。</summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("reused name", true)]
    [InlineData("none", false)]
    public async Task FileInUseWhenItsTurnComes_IsNotTakenForAnother(string identities, bool isManual)
    {
        Mount(identities);
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song, options: isManual ? PickNumber() : null);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        using (new FileStream(song, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(ContentPrint.Read(song));
            await Runner.ExecuteTaskAsync(task, null);
        }
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
    }

    /// <summary>核对过还是那一个，接着读里面有什么的时候换成了另一个。记下的是换上来的那一个的话，编号就用错了，要从头再核对一次。</summary>
    /// <param name="identities">none 是存储不提供标识，换上来的长度和修改时间又都一样，靠内容的样本分清。</param>
    /// <param name="isScanned">后台给换上来的那一个识别出了候选。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, "none")]
    [InlineData(false, "none", true)]
    [InlineData(true, "none")]
    public async Task FileReplacedWhileItIsBeingRead_TheNumberIsNotUsedForTheNewOne(bool isFolder, string identities = "", bool isScanned = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (path, song) = isFolder ? (At("专辑"), At("专辑", "01.mp3")) : (At("A.mp3"), At("A.mp3"));
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(path, options: PickNumber());
        var (isReplaced, modified) = (false, File.GetLastWriteTimeUtc(song));
        _storage.AlterListing = found =>
        {
            if (isReplaced) return found;
            isReplaced = true;
            MoveFolder(path, Folder + "-别处");
            Thread.Sleep(20);
            if (identities.Length == 0) Write(song, "新放进来的，长得多，长得多");
            else File.SetLastWriteTimeUtc(Write(song, "别的"), modified);
            return found;
        };
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = async (_, _) =>
        {
            if (before != default || !isScanned) return Answer("matched");
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "自动猜的"));
            await IdentifyAsync(path, isScan: true);
            before = await ReadRowAsync(path);
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.True(isReplaced);
        Assert.Equal(before == default ? [] : [$"{Path.GetFileName(path)} = 自动猜的"], await RowsAsync());
        if (before != default) Assert.Equal(before, await ReadRowAsync(path));
        Assert.False(IsSuccessful(task));
    }

    /// <summary>存储很慢，点了之后隔了好一会儿才看清，这时已经换成了另一首，存储又不提供标识。看到的不是他点的那一首，编号不能用在它上面。</summary>
    [Fact]
    public async Task SongReplacedBeforeItCouldBeSeen_TheNumberIsNotUsedForTheNewOne()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        using var isReplaced = new ManualResetEventSlim();
        _storage.AlterListing = found =>
        {
            isReplaced.Wait(TimeSpan.FromSeconds(30));
            return found;
        };
        var task = await SubmitAsync(song, options: PickNumber());
        _storage.AlterListing = null;
        File.Move(song, Folder + "-别处.mp3");
        Write(song, "新放进来的，长得多");
        await Task.Delay(100); // 提交的时候最多等一秒，要比它再久一点
        isReplaced.Set();
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Empty(await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>待识别列表里的，排队的时候改了名，记录跟了过去，用户在新的名字上把它移除了，文件又改了回来。移除的就是他点的那一条，不能又识别、加回来。</summary>
    [Fact]
    public async Task KnownSourceRemovedUnderAnotherNameWhileQueued_IsNotIdentified()
    {
        if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        await IdentifyAsync(At("A.mp3"));
        var task = await SubmitAsync(At("A.mp3"));
        await RenameAndFollowAsync(At("A.mp3"), At("B.mp3"));
        await RemoveAsync(At("B.mp3"));
        MoveFolder(At("B.mp3"), At("A.mp3"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Empty(await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>一次点了很多个，存储又慢，里面有什么要列很久。不能逐个等，也不能同时都去列，把存储占满。</summary>
    [Fact]
    public async Task ManySubmittedOnASlowStorage_AreQueuedWithoutWaitingForEachOne()
    {
        Mount("none");
        var songs = Enumerable.Range(1, 12).Select(i => Write(At($"{i:D2}.mp3"), $"第 {i} 首")).ToArray();
        var (running, most) = (0, 0);
        using var isListed = new ManualResetEventSlim();
        _storage.AlterListing = found =>
        {
            var now = Interlocked.Increment(ref running);
            lock (songs) most = Math.Max(most, now);
            isListed.Wait(TimeSpan.FromSeconds(60));
            Interlocked.Decrement(ref running);
            return found;
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var seeing = new List<Task<Sight>>();
        foreach (var song in songs) seeing.Add(Assert.IsType<SingleSourceIdentificationTask>(Root.GetRequiredService<TaskMetadataStore>().Find(await SubmitAsync(song))!.Task).Trail!.Asked!);
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(9));
        isListed.Set();
        await Task.WhenAll(seeing);
        Assert.Equal(2, most);
    }

    /// <summary>点了识别之后整理过文件夹：多出来的一层去掉了，或者文件都拿出来，重新建了文件夹再放回去。文件夹是另一个，里面的每一首都还是原来的，照样用他选的编号，结果也照样入库。</summary>
    /// <param name="isNested">解压出来多了一层，把里面的一层挪了出来。</param>
    /// <param name="isQueued">还没有轮到的时候整理的，不然是问站点的时候。</param>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AlbumTidiedMeanwhile_IsStillTheOneTheUserClicked(bool isNested, bool isQueued)
    {
        if (!CanProve) return;
        var (album, outer) = (At("A"), Folder + "-外面的一层");
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(Path.Combine(isNested ? At("A", "A") : album, name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = async (_, _) =>
        {
            if (!isQueued) await TidyAsync();
            return Answer("matched");
        };
        var task = await SubmitAsync(album, options: PickNumber(isImported: true));
        if (isQueued) await TidyAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A = A"], await RowsAsync());
        Assert.True(IsSuccessful(task));
        Assert.Equal(1, await CountMediasAsync());

        async Task TidyAsync()
        {
            await Task.Delay(20);
            MoveFolder(album, outer);
            if (isNested) MoveFolder(Path.Combine(outer, "A"), album);
            else
            {
                Directory.CreateDirectory(album);
                foreach (var file in Directory.GetFiles(outer)) File.Move(file, Path.Combine(album, Path.GetFileName(file)));
            }
        }
    }

    /// <summary>用户选了编号的专辑，核对过之后、正在列里面的文件的时候，只把里面的换成了另一张，文件夹还是那一个。编号不能用在新的这一张上。</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("none", false)]
    public async Task AlbumRefilledWhileItIsBeingRead_TheNumberIsNotUsedForTheNewOne(string identities, bool isImported)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (album, isReplaced) = (At("专辑"), false);
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(album, options: PickNumber(isImported: isImported));
        _storage.AlterListing = found =>
        {
            if (isReplaced) return found;
            isReplaced = true;
            foreach (var file in Directory.GetFiles(album)) File.Move(file, Path.Combine(Directory.CreateDirectory(Folder + "-别处").FullName, Path.GetFileName(file)));
            Thread.Sleep(20);
            Write(At("专辑", "11.mp3"), "另一张专辑里的，完全不一样，长得多，长得多");
            return new MediaSource(album);
        };
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.True(isReplaced);
        Assert.Empty(await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>
    /// 每一首都一样长、时间也一样的专辑，存储不提供标识，光看大小和时间分不清哪首是哪首。换成了另一张同样的专辑，取过样本的那一首对不上，用户选的编号不能用。只是其中一首改过标签、删掉了的，还是原来那一张。
    /// </summary>
    /// <param name="how">replaced 是换成了另一张，renamed 也是，叫别的名字，lead 是只有第一首叫别的名字，uneven 还有一首特别长，两张都是。retagged、deleted 是第一首改过、删掉了，tagged 是在开头加了标签。reversed 是次序倒了过来，每一首都叫别的曲子用过的名字。tidied 是每一首都换了个整齐的名字。</param>
    /// <param name="count">原来有几首。超过十首的，记下的不是全部。</param>
    /// <param name="left">现在有几首。</param>
    [Theory]
    [InlineData("replaced", "none", 6, 6)]
    [InlineData("replaced", "none", 6, 5)]
    [InlineData("replaced", "none", 6, 4)]
    [InlineData("renamed", "none", 6, 6)]
    [InlineData("renamed", "none", 6, 4)]
    [InlineData("lead", "none", 6, 6)]
    [InlineData("lead", "none", 14, 14)]
    [InlineData("renamed", "none", 10, 10)]
    [InlineData("renamed", "none", 14, 14)]
    [InlineData("renamed", "none", 14, 12)]
    [InlineData("replaced", "none", 14, 14)]
    [InlineData("uneven", "none", 2, 2)]
    [InlineData("retagged", "none", 8, 8)]
    [InlineData("retagged", "none", 14, 14)]
    [InlineData("retagged", "", 14, 14)]
    [InlineData("tagged", "none", 8, 8)]
    [InlineData("tagged", "none", 14, 14)]
    [InlineData("tidied", "none", 14, 14)]
    [InlineData("reversed", "none", 14, 14)]
    [InlineData("reversed", "none", 8, 8)]
    [InlineData("deleted", "none", 8, 7)]
    [InlineData("deleted", "none", 10, 9)]
    [InlineData("deleted", "none", 14, 13)]
    [InlineData("deleted", "", 14, 13)]
    public async Task AlbumOfEquallyLongTracks_IsToldApartByTheSample(string how, string identities, int count, int left)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (time, first, isAnother) = (DateTime.UtcNow.AddDays(-1), At("专辑", "01.wav"), how is "replaced" or "renamed" or "uneven" or "lead");
        string Rest(int i) => how == "uneven" && i == 1 ? "，特别长，比别的加起来都长" : "";
        for (var i = 1; i <= count; i++) File.SetLastWriteTimeUtc(Write(At("专辑", $"{i:D2}.wav"), $"第 {i:D2} 首，一样长{Rest(i)}"), time);
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(At("专辑"), options: PickNumber());
        if (isAnother)
        {
            MoveFolder(At("专辑"), Folder + "-别处");
            for (var i = 1; i <= left; i++) File.SetLastWriteTimeUtc(Write(At("专辑", $"{(how == "replaced" || how == "lead" && i > 1 ? "" : "新 ")}{i:D2}.wav"), $"另 {i:D2} 张，一样长{Rest(i)}"), time);
        }
        if (how == "retagged") Retag(first);
        if (how == "tagged") Write(first, "新的标签，" + File.ReadAllText(first));
        if (how == "deleted") File.Delete(first);
        if (how == "tidied") for (var i = 1; i <= count; i++) File.Move(At("专辑", $"{i:D2}.wav"), At("专辑", $"第一张 - {i:D2}.wav"));
        if (how == "reversed") for (var i = 1; i <= count / 2; i++) Swap(At("专辑", $"{i:D2}.wav"), At("专辑", $"{count + 1 - i:D2}.wav"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(isAnother ? [] : ["专辑 = A"], await RowsAsync());
        Assert.Equal(!isAnother, IsSuccessful(task));
    }
}
