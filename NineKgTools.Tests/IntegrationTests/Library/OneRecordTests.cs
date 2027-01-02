using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 同一个文件只留一条记录，登记在它现在的名字上。识别要等站点、等别的操作写完库，这期间用户可能改了名，在另一个窗口里照新的名字填好、移除过，别的任务也可能登记了它。
/// 用户填的、改过的不能丢，移除过的不能加回来，见 <see cref="SourceService.SettleAsync"/>。
/// </summary>
public sealed partial class OneRecordTests(ITestOutputHelper output) : RenameFixture(patience: 5, settle: 0.4, check: 1, output)
{
    private static readonly AsyncLocal<string> Who = new(); // 是哪个任务在写库

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        base.ConfigureServices(services, config);
        config.Tasks.RetryCount = 0;
    }

    private UnifiedTaskService Runner => Root.GetRequiredService<UnifiedTaskService>();

    /// <summary>系统给的标识能证明是哪一个文件。FAT32 和 exFAT 上不能，改名之后编号会变，也会给别的文件用。那里分不清的照规则留在原处、不登记，和能证明的不一样。</summary>
    private bool CanProve => FileIdentity.IsProof(FileIdentity.Read(Folder));

    /// <summary>标识是 Windows 的那一种，编号变了就是另一个文件。</summary>
    private bool HasWindowsIdentities => FileIdentity.Read(Folder)?.StartsWith("win:") == true;

    /// <summary>用户点的识别，或者扫描时发现的。还没有轮到。</summary>
    private async Task<string> SubmitAsync(string path, bool isScan = false, bool isImported = false, IdentificationOptions? options = null) => isScan ? await ScanOnceAsync(path, isImported: isImported)
        : await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path, options ?? new IdentificationOptions { AutoAddToDatabase = isImported }));

    /// <summary>用户选了站点、填了编号，结果先留成候选。</summary>
    /// <param name="isImported">策略选的是“自动”，匹配上了直接入库。</param>
    private IdentificationOptions PickNumber(string id = "1", bool isImported = false)
    {
        if (isImported) return new() { Strategy = IdentificationStrategy.Auto, PreferredWebsite = Website.Definition.Name, WebsiteSpecificId = id, AutoAddToDatabase = true };
        var options = IdentificationOptions.CreateManual(Website.Definition.Name, id);
        options.AutoAddToDatabase = false;
        return options;
    }

    private async Task IdentifyAsync(string path, bool isScan = false, bool isImported = false) => await Runner.ExecuteTaskAsync(await SubmitAsync(path, isScan, isImported), null);

    /// <summary>开始监视，等登记过的对完第一遍。标识靠不住的存储上，还没有对完就改了名的分不清，记录留在原处。</summary>
    private async Task WatchAsync()
    {
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = false }));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    private string ReadMessage(string task) => Runner.GetExecutionHistory().Single(item => item.TaskId == task).Message!;

    private bool IsSuccessful(string task) => Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success;

    /// <summary>别的程序正占着，读不了内容，大小和时间还看得到。</summary>
    private static FileStream Hold(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);

    private static InvalidOperationException DatabaseIsLocked() => new("SQLite Error 5: 'database is locked'.");

    /// <summary>站点怎样答复：matched 匹配上了，imported 是匹配上了、直接入库，unmatched 没有匹配上。</summary>
    private static WorkMetadata? Answer(string answer, string title = "A") => answer == "unmatched" ? null : AudioWork(title, "1");

    /// <summary>移除登记过的，不论有没有结果。</summary>
    private async Task RemoveAsync(string path)
    {
        var (id, media) = await Use<MediaDbContext>().RunAsync(async db => await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync(s => s.FullPath == path) is var source ? (source.Id, source.MediaBase?.Id) : default);
        if (media is { } imported) await Use<MediaService>().RunAsync(async s => { await s.RemoveMediaAsync(imported); return true; });
        else
        {
            if (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(id)) is { } draft) await Use<PendingIdentificationService>().RunAsync(async s => { await s.DiscardAsync(draft); return true; });
            await Use<SourceService>().RunAsync(async s => { await s.RemoveUnidentifiedAsync(id); return true; });
        }
    }

    /// <summary>
    /// 写进去之前要等别的操作，这时用户改了名，又在另一个窗口里照新的名字填好了资料，或者填好之后又移除了。旧任务不能在原来的名字上多留一条，也不能把移除的加回来，不用等下次扫描。
    /// </summary>
    /// <param name="what">另一个窗口里做了什么。unmatched 是照新的名字识别过，没有匹配上，用户点的这一次的结果要记在它上面。</param>
    /// <param name="answer">见 <see cref="Answer"/>。preview 是在对话框里识别，没有匹配上。</param>
    /// <param name="isScan">不是用户自己点的，是扫描时发现的。</param>
    /// <param name="identities">none 是存储不提供标识。</param>
    [Theory]
    [InlineData("filled in", "matched", false)]
    [InlineData("filled in", "matched", true)]
    [InlineData("filled in", "unmatched", false)]
    [InlineData("filled in", "unmatched", true)]
    [InlineData("filled in", "imported", false)]
    [InlineData("filled in", "imported", true)]
    [InlineData("filled in", "preview", false)]
    [InlineData("filled in", "matched", false, "none")]
    [InlineData("filled in", "matched", true, "none")]
    [InlineData("filled in", "imported", false, "none")]
    [InlineData("filled in", "preview", false, "none")]
    [InlineData("removed", "matched", false)]
    [InlineData("removed", "matched", true)]
    [InlineData("removed", "unmatched", false)]
    [InlineData("removed", "unmatched", true)]
    [InlineData("removed", "imported", false)]
    [InlineData("removed", "imported", true)]
    [InlineData("removed", "preview", false)]
    [InlineData("removed", "matched", false, "none")]
    [InlineData("removed", "matched", true, "none")]
    [InlineData("removed", "imported", false, "none")]
    [InlineData("removed", "preview", false, "none")]
    [InlineData("unmatched", "matched", false)]
    [InlineData("unmatched", "imported", false)]
    [InlineData("unmatched", "matched", false, "none")]
    public async Task WhatTheUserDidWhileTheOldNameWasBeingWritten_IsKept(string what, string answer, bool isScan, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) =>
        {
            if (File.Exists(At("A.mp3")) || _beforeWriting != null) _beforeWriting = ElsewhereAsync;
            return Task.FromResult(answer == "preview" ? null : Answer(answer));
        };
        var task = answer == "preview" ? null : await SubmitAsync(At("A.mp3"), isScan, answer == "imported");
        if (task == null) await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("A.mp3"), options: null));
        else await Runner.ExecuteTaskAsync(task, null);
        string[] expected = what switch { "filled in" => ["B.mp3 = 用户自己填的"], "removed" => [], _ => ["B.mp3 = A"] };
        Assert.Equal(expected, await RowsAsync());
        Assert.Equal(what == "unmatched" && answer == "imported" ? 1 : 0, await Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync()));
        if (task != null && !isScan) Assert.Equal(what == "unmatched", Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
        await ScanAllAsync();
        Assert.Equal(what == "removed" ? [answer is "unmatched" or "preview" ? "B.mp3 = " : "B.mp3 = A"] : expected, await RowsAsync()); // 移除过的，用户再扫描才会重新出现

        async Task ElsewhereAsync()
        {
            MoveFolder(At("A.mp3"), At("B.mp3"));
            if (what == "unmatched")
            {
                var respond = Website.RespondAsync;
                Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
                await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("B.mp3"), options: null));
                Website.RespondAsync = respond;
            }
            else await StageAsync(At("B.mp3"), "用户自己填的");
            if (what == "removed") await RemoveAsync(At("B.mp3"));
        }
    }

    /// <summary>登记过的一条，结果正等着写的时候文件改了名，监视、扫描先把记录对到了新的名字上。结果写到那里，不能因为原来的名字上没有了就丢掉。</summary>
    /// <param name="had">unmatched 是在待识别列表里，automatic 是有后台识别出来的候选。</param>
    [Theory]
    [InlineData("unmatched", false)]
    [InlineData("unmatched", true)]
    [InlineData("automatic", false)]
    public async Task RecordFollowsWhileTheResultWaits_TheResultIsWrittenThere(string had, bool isImported)
    {
        if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(had == "automatic" ? Answer("matched", "自动猜的") : null);
        await IdentifyAsync(At("A.mp3"), isScan: true);
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () => RenameAndFollowAsync(At("A.mp3"), At("B.mp3"));
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"), isImported: isImported);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.Equal((1, isImported ? 1 : 0), ((await ReadRowAsync(At("B.mp3"))).Id, await CountMediasAsync()));
        Assert.True(IsSuccessful(task));
    }

    /// <summary>同上，每一次写库之前都可能又有变化。</summary>
    /// <param name="steps">
    /// 每次写库之前做什么，用分号隔开：fill 是照现在的名字填好候选，import 是在对话框里填好、入库，look 是在对话框里识别、没有匹配上，edit 是改过这次识别出来的候选，refine 是打开自己填好的又改了一次，remove 是移除它，
    /// align 是监视、扫描把记录对了一遍，别的都是改成这个名字。
    /// </param>
    /// <param name="expected">最后有哪些，用竖线隔开。</param>
    /// <param name="answer">见 <see cref="Answer"/>。</param>
    /// <param name="identities">none 是存储不提供标识，看内容是不是一样。</param>
    [Theory]
    [InlineData("fill remove", "", "matched")]
    [InlineData("fill remove", "", "matched", true)]
    [InlineData("fill remove", "", "unmatched")]
    [InlineData("fill remove", "", "imported")]
    [InlineData("fill; remove", "", "imported")] // 没能入库，留成候选的时候才移除的
    [InlineData("B; C", "C.mp3 = A", "matched")]
    [InlineData("B; C", "C.mp3 = A", "imported", true)]
    [InlineData("B; C; D", "D.mp3 = A", "matched")]
    [InlineData("B; align C", "C.mp3 = A", "matched")]
    [InlineData("B; align C", "C.mp3 = ", "unmatched")]
    [InlineData("B; align C", "C.mp3 = A", "imported")]
    [InlineData("B; C fill", "C.mp3 = 用户填的 1", "matched")]
    [InlineData("B; C fill", "C.mp3 = 用户填的 1", "imported")]
    [InlineData("B; C; D fill", "D.mp3 = 用户填的 1", "imported")] // 自己跟过去过一次，还认得出来是刚入库的那一条
    [InlineData("B; fill remove", "", "matched")] // 正要跟过去的时候才移除的
    [InlineData("B; fill remove", "", "imported")]
    [InlineData("B; fill remove align", "", "matched")] // 被对到了移除过的名字上
    [InlineData("B; fill remove align", "", "unmatched")]
    [InlineData("B; fill remove align", "", "imported")]
    [InlineData("B; fill remove; edit", "B.mp3 = 用户填的 2", "matched")] // 正要撤回，用户刚好改过它
    [InlineData("B; align remove", "", "matched")] // 刚登记好，正要核对就在别的窗口里移除了
    [InlineData("B; align remove", "", "unmatched")]
    [InlineData("B; align remove", "", "imported")]
    [InlineData("B; A; fill remove", "", "matched")] // 改走了又改了回来，在原来的名字上移除的也算
    [InlineData("B fill; remove", "", "matched")] // 正要让给用户填的那一条，用户又移除了
    [InlineData("B import; remove", "", "matched")]
    [InlineData("B import; remove", "", "imported", true)]
    [InlineData("B; align C fill", "C.mp3 = 用户填的 1", "matched")]
    [InlineData("B; align C fill", "C.mp3 = 用户填的 1", "imported")]
    [InlineData("B fill C", "C.mp3 = 用户填的 1", "matched")]
    [InlineData("B fill refine C", "C.mp3 = 用户填的 2", "matched")]
    [InlineData("B fill refine C", "C.mp3 = 用户填的 2", "imported", true, "none")]
    [InlineData("B fill C", "C.mp3 = 用户填的 1", "imported", true)]
    [InlineData("B fill A", "A.mp3 = 用户填的 1", "matched")]
    [InlineData("B fill A", "A.mp3 = 用户填的 1", "imported")]
    [InlineData("B fill remove C", "", "matched")] // 移除的是这个文件，再改成没有移除过的名字也不能又加回来
    [InlineData("B fill remove C", "", "imported", true)]
    [InlineData("B fill remove C", "", "unmatched")]
    [InlineData("B fill remove C", "", "matched", false, "none")]
    [InlineData("B; fill remove C", "", "matched")] // 写进去之后、跟过去之前才移除的
    [InlineData("B; fill remove C", "", "imported")]
    [InlineData("B fill remove A", "", "matched")]
    [InlineData("B import C", "C.mp3 = 用户填的 1", "imported")]
    [InlineData("B; C import", "C.mp3 = 用户填的 1", "imported")]
    [InlineData("B; import", "B.mp3 = 用户填的 1", "matched")]
    [InlineData("B fill C import", "B.mp3 = 用户填的 1 | C.mp3 = 用户填的 2", "matched")] // 两条都是用户填的，都留着
    [InlineData("B fill C; edit", "B.mp3 = 用户填的 1 | C.mp3 = 用户填的 2", "matched")]
    [InlineData("B import C fill", "B.mp3 = 用户填的 1 | C.mp3 = 用户填的 2", "matched")]
    [InlineData("B look", "B.mp3 = ", "unmatched")]
    [InlineData("B look C", "C.mp3 = A", "matched")]
    [InlineData("B look; fill", "B.mp3 = 用户填的 1", "matched")] // 正要换掉没有匹配上的那一条，用户刚好填好了它
    [InlineData("C look A; B", "B.mp3 = A", "matched")] // 正要去掉多余的那一条，又改了名
    [InlineData("子/B; B align", "B.mp3 = A", "matched", true)] // 挪走了，正要撤回，又挪了回来，记录对了过去
    [InlineData("a; look b", "b.mp3 = A", "matched")] // 先后叫过的两个名字只有大小写不一样
    [InlineData("a; look b", "b.mp3 = ", "unmatched")]
    [InlineData("a; fill b", "b.mp3 = 用户填的 1", "matched")]
    [InlineData("a; look b", "b.mp3 = A", "matched", false, "none")]
    [InlineData("a; fill b", "b.mp3 = 用户填的 1", "matched", true, "none")]
    [InlineData("b fill B", "B.mp3 = 用户填的 1", "matched")] // 照另一种大小写填好的
    [InlineData("b look B", "B.mp3 = ", "unmatched")]
    [InlineData("b fill B", "B.mp3 = 用户填的 1", "matched", true, "none")]
    [InlineData("B; align C", "C.mp3 = A", "matched", false, "none")]
    [InlineData("B; align C fill", "C.mp3 = 用户填的 1", "imported", false, "none")]
    [InlineData("B fill C", "C.mp3 = 用户填的 1", "matched", false, "none")]
    [InlineData("B fill C", "C.mp3 = 用户填的 1", "imported", true, "none")]
    [InlineData("B fill A", "A.mp3 = 用户填的 1", "matched", true, "none")]
    [InlineData("B import C", "C.mp3 = 用户填的 1", "imported", false, "none")]
    [InlineData("B look C", "C.mp3 = A", "matched", false, "none")]
    [InlineData("B look A", "A.mp3 = ", "unmatched", false, "none")]
    public async Task WhateverHappensBetweenTheWrites_TheUsersRecordIsKeptAndThereIsOnlyOne(string steps, string expected, string answer, bool isScan = false, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        string Place(string name) => At([.. $"{name}.mp3".Split('/')]);
        Write(At("A.mp3"), "作品");
        if (steps.Contains('/') && !CanProve || steps.StartsWith('a') && !CanRespell()) return; // 挪了地方的只认标识
        Write(At("子", "说明.txt"), "这里还有别的");
        var (current, count, isElsewhere, moments) = ("A", 0, false, new Queue<string>(steps.Split(';')));
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult<WorkMetadata?>(null);
            if (count == 0 && moments.Count > 0) _beforeWriting = NextAsync;
            return Task.FromResult(Answer(answer));
        };
        var task = await SubmitAsync(At("A.mp3"), isScan, answer == "imported");
        await Runner.ExecuteTaskAsync(task, null).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Empty(moments); // 每一步都做到了
        // 不区分大小写的系统上，记录可能还是另一种写法，下次扫描时再改
        Assert.Equal(expected.Split(" | ", StringSplitOptions.RemoveEmptyEntries), await RowsAsync(), File.Exists(At("子", "说明.TXT")) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (expected.Length == 0 && !isScan) Assert.False(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success); // 一条都没有留下，不能说存好了

        async Task NextAsync()
        {
            isElsewhere = true;
            foreach (var step in moments.Dequeue().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (step == "look") await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(Place(current), options: null));
                else if (step == "fill") await StageAsync(Place(current), $"用户填的 {++count}");
                else if (step == "import") await ImportAsync(Place(current), $"用户填的 {++count}");
                else if (step == "edit") await EditAsync("A", $"用户填的 {++count}");
                else if (step == "refine") await EditAsync($"用户填的 {count}", $"用户填的 {++count}");
                else if (step == "remove") await RemoveAsync(Place(current));
                else if (step == "align") await Monitor.AlignAsync(Folder, again: true, default);
                else
                {
                    MoveFolder(Place(current), Place(step));
                    current = step;
                }
            isElsewhere = false;
            if (moments.Count > 0) _beforeWriting = NextAsync;
        }
    }

    /// <summary>用户打开候选改过标题，还没有入库。</summary>
    private async Task EditAsync(string title, string edited)
    {
        foreach (var id in await Use<MediaDbContext>().RunAsync(db => db.PendingIdentifications.Select(p => p.MediaSourceId).ToListAsync()))
            if (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(id)) is { } draft && draft.Preview.Title == title)
            {
                draft.Preview.Title = edited;
                await Use<FilesService>().RunAsync(s => s.SavePendingAsync(draft));
            }
    }

    /// <summary>
    /// 同一个文件同时有两次识别：扫描发现了它，用户自己又点了一次，用户点的不等后台的，或者连着点了两次。正要写进去的时候改了名，两边都会看见对方登记的那一条，不能都让掉，一条也不剩。
    /// </summary>
    [Theory]
    [InlineData("matched")]
    [InlineData("imported")]
    [InlineData("unmatched")]
    [InlineData("matched", true)]
    [InlineData("imported", true)]
    [InlineData("unmatched", true)]
    public async Task IdentifiedTwiceAtOnce_RenamedWhileWriting_LeavesOneRecord(string answer, bool isDoubleClick = false)
    {
        Write(At("A.mp3"), "作品");
        var (renamed, isTaken, asked) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), 0);
        Website.RespondAsync = async (_, _) =>
        {
            if (Who.Value == "first" && ++asked == 1) await renamed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            else if (Who.Value == "first") await UntilAsync(async () => (await RowsAsync()).Any(row => row.StartsWith("A.mp3"))); // 用户的已经写进去了
            return Answer(answer);
        };
        var tasks = new[] { await SubmitAsync(At("A.mp3"), isScan: !isDoubleClick, answer == "imported"), await SubmitAsync(At("A.mp3"), isImported: answer == "imported") };
        _beforeWriting = NextAsync;
        await Task.WhenAll(Task.Run(() => { Who.Value = "first"; return Runner.ExecuteTaskAsync(tasks[0], null); }), Task.Run(() => { Who.Value = "user"; return Runner.ExecuteTaskAsync(tasks[1], null); })).WaitAsync(TimeSpan.FromSeconds(60));
        _beforeWriting = null;
        Assert.Equal([$"B.mp3 = {(answer == "unmatched" ? "" : "A")}"], await RowsAsync());
        Assert.Equal(answer == "imported" ? 1 : 0, await Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync()));

        async Task NextAsync()
        {
            _beforeWriting = NextAsync;
            var isNewNameTaken = (await RowsAsync()).Any(row => row.StartsWith("B.mp3"));
            if (Who.Value == "user" && !renamed.Task.IsCompleted)
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                renamed.SetResult();
            }
            else if (Who.Value == "user" && isNewNameTaken) isTaken.TrySetResult(); // 用户的这一次看见了新的名字上已经有一条
            else if (Who.Value == "first" && isNewNameTaken) await Task.WhenAny(isTaken.Task, Task.Delay(3000)); // 另一次也看见了原来的名字上还有一条
        }
    }

    /// <summary>同上，已经在待识别列表里的，再识别一次时也一样：没有结果的那一条不能留在原来的名字上。</summary>
    /// <param name="when">什么时候改的名、填好的。retry 是上一次站点没有答复，过一会儿自己重试的时候。</param>
    [Theory]
    [InlineData("writing", false)]
    [InlineData("writing", true)]
    [InlineData("writing", false, true)]
    [InlineData("asking", false)]
    [InlineData("asking", true)]
    [InlineData("retry", false)]
    [InlineData("retry", true)]
    public async Task KnownSourceFilledInByItsNewName_IsNotLeftBehind(string when, bool isScan, bool isImported = false)
    {
        Write(At("A.mp3"), "作品");
        if (when == "retry") Root.GetRequiredService<Config>().Tasks.RetryCount = 3;
        if (when == "retry") Website.RespondAsync = (_, _) => throw new TimeoutException();
        var task = await SubmitAsync(At("A.mp3"), isScan, isImported);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = "], await RowsAsync());
        if (when != "retry") task = await SubmitAsync(At("A.mp3"), isScan, isImported);
        Website.RespondAsync = async (_, _) =>
        {
            if (File.Exists(At("A.mp3")) && when == "writing") _beforeWriting = ElsewhereAsync;
            else if (File.Exists(At("A.mp3"))) await ElsewhereAsync();
            return AudioWork("A", "1");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = 用户自己填的"], await RowsAsync());

        async Task ElsewhereAsync()
        {
            MoveFolder(At("A.mp3"), At("B.mp3"));
            await StageAsync(At("B.mp3"), "用户自己填的");
        }
    }

    /// <summary>同上，原来就有候选，用户点了重新识别。原来的是他自己填的，这次换掉了，再撤回就都没有了，两条都留着。原来的只是自动识别出来的，照样只留他填的。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateIdentifiedAgainWhileItsNewNameIsFilledIn_IsKeptIfItWasTheUsers(bool isAutomatic)
    {
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "原来的候选"));
        if (isAutomatic) await IdentifyAsync(At("A.mp3"), isScan: true);
        else await StageAsync(At("A.mp3"), "原来的候选");
        Assert.Equal(["A.mp3 = 原来的候选"], await RowsAsync());
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                await StageAsync(At("B.mp3"), "用户自己填的");
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(isAutomatic ? ["B.mp3 = 用户自己填的"] : ["A.mp3 = A", "B.mp3 = 用户自己填的"], await RowsAsync());
    }

    /// <summary>正要写进去的那一下移出了这个文件夹，找不到了。后台新发现的不登记，本来就在待识别列表里的、用户自己点的照样留着，可能只是暂时移走了。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task FileMovedAwayWhileWriting_OnlyNewFindingsAreTakenBack(bool isKnown, bool isScan)
    {
        Write(At("A.mp3"), "作品");
        if (isKnown) await IdentifyAsync(At("A.mp3"), isScan: true);
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                File.Move(At("A.mp3"), Folder + "-别处.mp3");
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer("matched"));
        };
        Write(At("说明.txt"), "这里还有别的");
        if (isKnown) await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.SiteFailures, new List<SiteFailure> { SiteFailure.Storage })));
        await IdentifyAsync(At("A.mp3"), isScan);
        Assert.Null(_beforeWriting);
        Assert.Equal(isKnown || !isScan ? ["A.mp3 = A"] : [], await RowsAsync());
    }

    /// <summary>用户自己入库的，写进去的那一下改了名。正在监视的，新的名字收到通知时库里还没有它，当成新文件识别，不能多出一条。没有监视的，下次扫描也不能。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileRenamedWhileTheUserAddsIt_IsRegisteredOnce(bool isWatched)
    {
        Write(At("A.mp3"), "作品");
        if (isWatched)
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        await Use<FilesService>().RunAsync(async s =>
        {
            var draft = (await s.BeginManualAddAsync(At("A.mp3"))).CreateDraft("用户自己填的", TopCategory.Audio);
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                if (isWatched) await UntilAsync(() => QueuedNames().Contains("B.mp3"));
            };
            return await s.CommitAsync(draft);
        });
        if (isWatched) await ExecuteQueuedAsync();
        else await ScanAllAsync();
        await Monitor.StopAsync(Folder);
        Assert.Equal(["B.mp3 = 用户自己填的"], await RowsAsync());
    }

    /// <summary>用户在别的窗口里照新的名字入了库，这次的结果让给它。它好好地在库里，任务不能说成没有保存。</summary>
    [Fact]
    public async Task WorkImportedMeanwhile_IsReportedAsInTheLibrary()
    {
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                await ImportAsync(At("B.mp3"), "用户自己填的");
            };
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = 用户自己填的"], await RowsAsync());
        Assert.Equal("已入库，保留原记录: 用户自己填的", ReadMessage(task));
    }

    /// <summary>用户照编号选了一部，结果正等着写进去、还在问站点的时候改了名，后台先识别了新的名字。自动识别的候选不能盖过用户选的。</summary>
    /// <param name="identities">reused place 是 exFAT 的样子，改名之后编号会变：新的名字上的文件已经登记在后台的那一条上，也不能当成是另一部的。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, "none")]
    [InlineData(true, "reused place")]
    [InlineData(false, "reused place")]
    public async Task WorkTheUserPicked_IsNotLostToAnAutomaticCandidate(bool isWriting, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        Write(At("A.mp3"), "作品");
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return AudioWork("自动猜的", "2");
            if (File.Exists(At("A.mp3")) && isWriting) _beforeWriting = ElsewhereAsync;
            else if (File.Exists(At("A.mp3"))) await ElsewhereAsync();
            return AudioWork("用户选的", "1");
        };
        var options = IdentificationOptions.CreateManual(Website.Definition.Name, "1");
        options.AutoAddToDatabase = false;
        await Runner.ExecuteTaskAsync(await SubmitAsync(At("A.mp3"), options: options), null);
        Assert.Equal(["B.mp3 = 用户选的"], await RowsAsync());

        async Task ElsewhereAsync()
        {
            MoveFolder(At("A.mp3"), At("B.mp3"));
            isElsewhere = true;
            await IdentifyAsync(At("B.mp3"), isScan: true);
            isElsewhere = false;
        }
    }

    /// <summary>
    /// 反过来，正要直接入库的时候改了名，用户照新的名字又识别了一次。扫描识别的让给用户点的，自动入库的撤回。前一次也是他自己点的，已经入了库，后一次留下的候选就用不着了。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, "reused place")]
    [InlineData(false, "reused place")]
    public async Task WorkIdentifiedAgainWhileItIsImported_LeavesOneRecord(bool isScan, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        Write(At("A.mp3"), "作品");
        var isElsewhere = false;
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult(Answer("matched", "后来选的"));
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                isElsewhere = true;
                await IdentifyAsync(At("B.mp3"));
                isElsewhere = false;
            };
            return Task.FromResult(Answer("imported", "先入库的"));
        };
        await IdentifyAsync(At("A.mp3"), isScan, isImported: true);
        Assert.Equal([isScan ? "B.mp3 = 后来选的" : "B.mp3 = 先入库的"], await RowsAsync());
        Assert.Equal(isScan ? 0 : 1, await Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync()));
    }

    /// <summary>同上，在待识别列表里的，存储不提供标识，记录自己跟不过去。选好的还没有存，也比自动识别的要紧。</summary>
    [Fact]
    public async Task WorkTheUserPickedForAKnownSource_IsNotLostToAnAutomaticCandidate()
    {
        Mount("none");
        Write(At("A.mp3"), "作品");
        await IdentifyAsync(At("A.mp3"));
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return AudioWork("自动猜的", "2");
            if (File.Exists(At("A.mp3")))
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                isElsewhere = true;
                await ScanAllAsync();
                isElsewhere = false;
            }
            return AudioWork("用户选的", "1");
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(["B.mp3 = 用户选的"], await RowsAsync());
    }

    /// <summary>以前登记过、选过播放器的，识别期间改了名，扫描、监视已经把它的记录对到了新的名字上。那里登记的就是它自己，不是另一个，结果记在它上面。</summary>
    [Fact]
    public async Task RecordThatFollowedWhileItWasIdentified_GetsTheResult()
    {
        if (!CanProve) return; // 没有收到通知的，要能证明是同一个
        var (path, player) = (Write(At("A.mp3"), "作品"), Write(Folder + "-播放器.exe", "播放器"));
        await Use<SourceService>().RunAsync(async s => await s.AddMediaSourceAsync(new MediaSource(path) { FileKey = await _storage.SeeAsync(path, default), EntryFilePath = player }));
        Website.RespondAsync = async (_, _) =>
        {
            if (File.Exists(path))
            {
                MoveFolder(path, At("B.mp3"));
                await Monitor.AlignAsync(Folder, again: true, default);
                Assert.Equal(["B.mp3 = "], await RowsAsync());
            }
            return AudioWork("A", "1");
        };
        await IdentifyAsync(path);
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.Equal((1, player), await Use<MediaDbContext>().RunAsync(async db => await db.MediaSources.SingleAsync() is var source ? (source.Id, source.EntryFilePath) : default));
    }

    /// <summary>
    /// 后台识别过的改了名，用户照新的名字点了识别，正要写进去的时候又改了回去。看得出是同一个，记在原来的名字上，不留两条。
    /// 标识证明不了的（不提供标识的，FAT32 和 exFAT 也是），后台识别的那时又没有取内容的样本的，说不准登记在那里的是不是它，可能是碰巧一样长的另一首，两条都留着。
    /// </summary>
    /// <param name="isSampled">后台识别之前，用户刚刚识别过同一个文件夹里的另一首，所以也取了样本，两边的一样。</param>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("reused name", false)]
    [InlineData("reused name", true)]
    public async Task WorkRenamedBackToTheNameTheScanFoundItBy_IsRegisteredOnce(string identities, bool isSampled)
    {
        if (identities.Length > 0) Mount(identities);
        if (isSampled) await IdentifyAsync(Write(At("说明.txt"), "用户刚刚识别过的另一个"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "自动猜的"));
        await IdentifyAsync(Write(At("B.mp3"), "作品"), isScan: true);
        MoveFolder(At("B.mp3"), At("A.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer("matched", "用户选的"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(!isSampled && (identities.Length > 0 || !CanProve) ? ["A.mp3 = 用户选的", "B.mp3 = 自动猜的"] : ["B.mp3 = 用户选的"], await WorksAsync());
    }

    /// <summary>没有改名，问站点的时候后台也识别了同一个，先写了进去。用户自己在别的窗口里填的、丢弃的不能盖掉。</summary>
    /// <param name="what">这期间发生了什么。automatic 是扫描识别出来的，unmatched 是扫描了、没有匹配上，staged 是用户自己填的，discarded 是扫描识别出来、用户又丢弃了的。</param>
    /// <param name="isKnown">本来就在待识别列表里，上次站点没有答复，扫描会再试。</param>
    [Theory]
    [InlineData("automatic", false)]
    [InlineData("automatic", true)]
    [InlineData("unmatched", false)]
    [InlineData("staged", false)]
    [InlineData("staged", true)]
    [InlineData("discarded", false)]
    [InlineData("discarded", true)]
    public async Task WorkTheUserPicked_ReplacesWhatTheScanFoundMeanwhile(string what, bool isKnown)
    {
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => throw new TimeoutException();
        if (isKnown) await IdentifyAsync(At("A.mp3"), isScan: true);
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return what == "unmatched" ? null : AudioWork("自动猜的", "2");
            isElsewhere = true;
            if (what == "staged") await StageAsync(At("A.mp3"), "用户自己填的");
            else await IdentifyAsync(At("A.mp3"), isScan: true);
            if (what == "discarded") await Use<PendingIdentificationService>().RunAsync(async s => { await s.DiscardAsync((await s.LoadDraftAsync(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Select(source => source.Id).SingleAsync())))!); return true; });
            isElsewhere = false;
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([what switch { "staged" => "A.mp3 = 用户自己填的", "discarded" => "A.mp3 = ", _ => "A.mp3 = 用户选的" }], await RowsAsync());
        Assert.Equal(what is "automatic" or "unmatched", Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
    }

    /// <summary>不是改名，是整理进了一个文件夹，用户在那里填好了。标识证明是同一个，原来的位置上不留。</summary>
    [Theory]
    [InlineData("matched", false)]
    [InlineData("matched", true)]
    [InlineData("imported", false)]
    [InlineData("unmatched", false)]
    public async Task FileTidiedIntoAFolderAndFilledInThere_IsRegisteredOnce(string answer, bool isScan)
    {
        if (!FileIdentity.IsProof(FileIdentity.Read(Write(At("A.mp3"), "作品")))) return;
        Website.RespondAsync = (_, _) =>
        {
            if (File.Exists(At("A.mp3")))
                _beforeWriting = async () =>
                {
                    Directory.CreateDirectory(At("整理过的"));
                    MoveFolder(At("A.mp3"), At("整理过的", "A.mp3"));
                    await StageAsync(At("整理过的", "A.mp3"), "用户自己填的");
                };
            return Task.FromResult(Answer(answer));
        };
        await IdentifyAsync(At("A.mp3"), isScan, answer == "imported");
        Assert.Equal(["整理过的/A.mp3 = 用户自己填的"], await RowsAsync());
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int LinkOnUnix([MarshalAs(UnmanagedType.LPUTF8Str)] string from, [MarshalAs(UnmanagedType.LPUTF8Str)] string to);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LinkOnWindows(string to, string from, IntPtr security);

    /// <summary>做一个硬链接。</summary>
    /// <returns>这个文件系统不支持的为 false。</returns>
    private static bool HardLink(string from, string to) => OperatingSystem.IsWindows() ? LinkOnWindows(to, from, IntPtr.Zero) : LinkOnUnix(from, to) == 0;

    /// <summary>下载文件夹里还有它的硬链接，识别过、没有匹配上，后来被下载工具删掉了。标识一样，可是库里要的是这一个，照样登记。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FileWhoseOtherHardLinkIsGone_IsStillRegistered(bool isImported, bool isScan)
    {
        var (kept, removed) = (Write(At("库", "作品.mp3"), "作品"), At("下载", "作品.mp3"));
        Directory.CreateDirectory(At("下载"));
        if (!HardLink(kept, removed)) return;
        var task = isScan ? await ScanOnceAsync(folder: At("库"), isImported: isImported) : await SubmitAsync(kept, isImported: isImported);
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(removed, options: null));
        Assert.Equal(["下载/作品.mp3 = "], await RowsAsync());
        File.Delete(removed);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["库/作品.mp3 = 作品"], await RowsAsync());
    }

    /// <summary>两个硬链接在同一个文件夹里，都还在。标识一样，可是各有各的名字，各登记各的。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HardLinksSideBySide_EachHaveTheirOwnRecord(bool isScan)
    {
        if (!HardLink(Write(At("A.mp3"), "作品"), At("B.mp3"))) return;
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(At("A.mp3"), isScan);
        await IdentifyAsync(At("B.mp3"), isScan);
        Assert.Equal(["A.mp3 = A", "B.mp3 = A"], await RowsAsync());
    }

    /// <summary>同上，正在识别一个的时候，用户填好了另一个，又给它改了名。那一条说的不是这一个，留在原处。</summary>
    [Fact]
    public async Task OtherHardLinkRenamedMeanwhile_KeepsItsOwnRecord()
    {
        if (!HardLink(Write(At("A.mp3"), "作品"), At("B.mp3"))) return;
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                await StageAsync(At("B.mp3"), "用户自己填的");
                MoveFolder(At("B.mp3"), At("C.mp3"));
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("A.mp3"), isScan: true);
        Assert.Equal(["A.mp3 = A", "B.mp3 = 用户自己填的"], await RowsAsync());
    }

    /// <summary>
    /// 请求识别之前就登记在别处、那里已经没有了的，标识一样也不在这里管。库里的那一个只是在自己的文件夹里改了名，正在识别的是下载文件夹里的另一个硬链接，不能把记录接过来。
    /// </summary>
    [Theory]
    [InlineData("matched", true)]
    [InlineData("matched", false)]
    [InlineData("unmatched", true)]
    [InlineData("unmatched", false)]
    public async Task OtherHardLinkRenamedBefore_KeepsItsWork(string answer, bool isScan)
    {
        var (song, link) = (Write(At("库", "作品.mp3"), "作品"), At("下载", "RJ123.mp3"));
        Directory.CreateDirectory(At("下载"));
        if (!HardLink(song, link)) return;
        await ImportAsync(song, "库里的");
        MoveFolder(song, At("库", "好听的.mp3"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer(answer));
        await Runner.ExecuteTaskAsync(isScan ? await ScanOnceAsync(folder: At("下载")) : await SubmitAsync(link), null);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ScanAllAsync(At("库"));
        Assert.Equal([answer == "matched" ? "下载/RJ123.mp3 = A" : "下载/RJ123.mp3 = ", "库/好听的.mp3 = 库里的"], await RowsAsync());
    }

    /// <summary>同上，以前的候选登记的那个硬链接删掉了。用户这次点的是列表里的另一条，他要的是新的结果，不能被以前的顶掉。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderCandidateElsewhere_DoesNotReplaceWhatTheUserJustPicked(bool isImported)
    {
        var (kept, removed) = (Write(At("库", "作品.mp3"), "作品"), At("下载", "作品.mp3"));
        Directory.CreateDirectory(At("下载"));
        if (!HardLink(kept, removed)) return;
        await StageAsync(removed, "以前的候选");
        await IdentifyAsync(kept);
        File.Delete(removed);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "这次选的"));
        var task = await SubmitAsync(kept, isImported: isImported);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["下载/作品.mp3 = 以前的候选", "库/作品.mp3 = 这次选的"], await RowsAsync());
        Assert.True(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
    }

    /// <summary>同上，以前的候选就登记在它原来的名字上，识别期间又改了回去。没有匹配上的让给它。</summary>
    /// <param name="isFilledIn">改回去之前叫过另一个名字，用户照那个名字也填好了一份。现在的名字上有丢不得的，那一份跟不过来，各留各的。</param>
    [Theory]
    [InlineData("matched", false)]
    [InlineData("unmatched", false)]
    [InlineData("unmatched", true)]
    public async Task OlderCandidateOnTheFormerName_IsKeptNextToWhatTheUserJustPicked(string answer, bool isFilledIn)
    {
        if (answer == "unmatched" && !CanProve) return; // 名字早就登记过，只有内容一样的，当作另一个
        await StageAsync(Write(At("B.mp3"), "作品"), "以前的候选");
        MoveFolder(At("B.mp3"), At("A.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("C.mp3"));
                if (isFilledIn) await StageAsync(At("C.mp3"), "用户自己填的");
                MoveFolder(At("C.mp3"), At("B.mp3"));
            };
            return Task.FromResult(Answer(answer));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(answer == "matched" ? ["A.mp3 = A", "B.mp3 = 以前的候选"] : isFilledIn ? ["B.mp3 = 以前的候选", "C.mp3 = 用户自己填的"] : ["B.mp3 = 以前的候选"], await RowsAsync());
    }

    /// <summary>存好之后刚找到新的名字，还没有去对，又改了名。看到的说明不了什么，要到最后的名字那里重新看，不能就留在原来的名字上。</summary>
    [Fact]
    public async Task FileRenamedAgainRightAfterItsNewNameIsFound_IsFollowed()
    {
        if (!CanProve) return; // 要读内容才认得出来的，停下来的时候还没有读到
        Write(At("A.mp3"), "作品");
        var isElsewhere = false;
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult<WorkMetadata?>(null);
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                isElsewhere = true;
                await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("B.mp3"), options: null));
            };
            return Task.FromResult(Answer("matched"));
        };
        var looking = _storage.PauseWhen("FindNewNameAsync", At("B.mp3"));
        var identifying = IdentifyAsync(At("A.mp3"));
        await looking.Reached;
        _storage.Alter = null;
        MoveFolder(At("B.mp3"), At("C.mp3"));
        looking.Continue();
        await identifying;
        Assert.Equal(["C.mp3 = A"], await RowsAsync());
    }

    /// <summary>
    /// 文件夹还是那一个，里面换成了另一张专辑，就不是同一部了。库里那张的记录留在原处，新的单独登记。
    /// </summary>
    /// <param name="when">什么时候换的：before 是识别之前，改了名，扫描按新的名字识别。back 是识别期间又改回了库里那张的名字。meanwhile 是识别期间，用户先按新的名字填好了，再换掉里面的、又改了名。</param>
    [Theory]
    [InlineData("before", "matched")]
    [InlineData("before", "unmatched")]
    [InlineData("back", "matched")]
    [InlineData("back", "unmatched")]
    [InlineData("meanwhile", "matched")]
    public async Task AlbumRefilledUnderAnotherName_IsNotTheSameWork(string when, string answer)
    {
        if (when == "back" && !CanProve) return; // 找不到新的名字，请用户再扫描一次
        Write(At("A", "01.mp3"), "第一张专辑");
        if (when != "meanwhile")
        {
            await ImportAsync(At("A"), "第一张");
            MoveFolder(At("A"), At("B"));
            Refill(At("B"));
        }
        Website.RespondAsync = (_, _) =>
        {
            if (when == "back")
                _beforeWriting = () =>
                {
                    MoveFolder(At("B"), At("A"));
                    return Task.CompletedTask;
                };
            else if (when == "meanwhile")
                _beforeWriting = async () =>
                {
                    MoveFolder(At("A"), At("B"));
                    await StageAsync(At("B"), "用户自己填的");
                    Refill(At("B"));
                    MoveFolder(At("B"), At("C"));
                };
            return Task.FromResult(Answer(answer, "另一张"));
        };
        await ScanAllAsync();
        Assert.Contains(when == "meanwhile" ? "B = 用户自己填的" : "A = 第一张", await RowsAsync());
        if (when != "meanwhile") Assert.Contains(answer == "matched" ? "B = 另一张" : "B = ", await RowsAsync());

        void Refill(string album)
        {
            File.Delete(Path.Combine(album, "01.mp3"));
            Write(Path.Combine(album, "另一首.mp3"), "另一张专辑，里面的完全不一样，也长得多");
        }
    }

    /// <summary>用户给没有匹配上的选过播放器、改过类型。识别期间改了名，在新的名字上又填好了一份，不能把选过的丢掉。</summary>
    /// <param name="isThere">选过的登记在新的名字上：原来就叫这个名字，识别期间又改了回去。</param>
    [Theory]
    [InlineData("player", false)]
    [InlineData("type", false)]
    [InlineData("player", true)]
    [InlineData("type", true)]
    public async Task WhatTheUserChoseForAnUnmatchedSource_IsNotDropped(string what, bool isThere)
    {
        var (a, b) = what == "type" ? ("A.mp4", "B.mp4") : ("A.mp3", "B.mp3");
        await IdentifyAsync(Write(At(a), "作品"));
        if (what == "player") await ChooseAsync(1, Write(At("播放器", "player.exe"), "播放器"));
        else await Use<SourceService>().RunAsync(async s => { await s.SetCategoryAsync(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync()), TopCategory.Audio); return true; });
        var chosen = await ReadAsync();
        if (isThere) MoveFolder(At(a), At(b));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At(isThere ? b : a), At(isThere ? a : b));
                if (!isThere) await StageAsync(At(b), "用户自己填的");
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At(isThere ? b : a));
        Assert.Equal(chosen, await ReadAsync());
        Assert.Equal(2, (await RowsAsync()).Length);

        Task<(string?, TopCategory)> ReadAsync() => Use<MediaDbContext>().RunAsync(async db => await db.MediaSources.AsNoTracking().SingleAsync(s => s.Id == 1) is var source ? (source.EntryFilePath, source.PossibleTopCategory) : default);
    }

    /// <summary>存储不提供标识，识别期间删掉了登记过的另一个。只是正好一样大的不是它，一模一样、但是早就登记过的、在别的文件夹里的说不清，各留各的。还在那里的当然也是。</summary>
    [Theory]
    [InlineData("same size")]
    [InlineData("registered before")]
    [InlineData("in another folder")]
    [InlineData("still there")]
    public async Task FileDeletedMeanwhile_WithoutIdentities_KeepsItsOwnRecord(string what)
    {
        Mount("none");
        var (song, other) = (Write(At("A.mp3"), "作品"), Write(what == "in another folder" ? At("子", "B.mp3") : At("B.mp3"), what == "same size" ? "别的" : "作品"));
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(song).AddDays(what == "same size" ? -1 : 0));
        if (what == "registered before") await StageAsync(other, "另一份");
        var isElsewhere = false;
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult<WorkMetadata?>(null);
            _beforeWriting = async () =>
            {
                isElsewhere = true;
                if (what is "same size" or "still there") await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(other, options: null));
                else if (what == "in another folder") await StageAsync(other, "另一份");
                if (what != "still there") File.Delete(other);
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(song);
        Assert.Equal(["A.mp3 = A", what switch { "registered before" => "B.mp3 = 另一份", "in another folder" => "子/B.mp3 = 另一份", _ => "B.mp3 = " }], await RowsAsync());
    }

    /// <summary>以前识别过、没有匹配上的专辑，里面的歌换过了，问站点的时候又改了名。原来的记录说的不是现在这些，跟不过去，也不能因此不登记。</summary>
    /// <param name="isReplaced">没有换过的，记录跟过去。</param>
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    public async Task AlbumWithOtherSongs_RenamedWhileIdentified_IsRegistered(bool isReplaced, bool isScan, bool isImported)
    {
        Write(At("A", "01.mp3"), "第一版");
        await ScanAllAsync();
        Assert.Equal(["A = "], await RowsAsync());
        if (isReplaced) File.Move(Write(Folder + "-new.mp3", "换上的更好的版本，完全不一样，长得多"), At("A", "01.mp3"), overwrite: true);
        Website.RespondAsync = (_, _) =>
        {
            if (Directory.Exists(At("A"))) MoveFolder(At("A"), At("B"));
            return Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        };
        await IdentifyAsync(At("A"), isScan, isImported);
        Assert.Equal(["B = 作品"], await RowsAsync());
    }

    /// <summary>记录正要跟过去的那一下，用户在另一个窗口里给它选了播放器，要留着。</summary>
    [Theory]
    [InlineData("matched")]
    [InlineData("unmatched")]
    public async Task PlayerChosenRightBeforeTheRecordFollows_IsKept(string answer)
    {
        Write(At("A.mp3"), "作品");
        var player = Write(Folder + "-播放器.exe", "播放器");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                _beforeWriting = () => ChooseAsync(1, player);
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer(answer));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Null(_beforeWriting);
        Assert.Equal((At("B.mp3"), player), await Use<MediaDbContext>().RunAsync(async db => await db.MediaSources.SingleAsync() is var source ? (source.FullPath, source.EntryFilePath) : default));
    }

    /// <summary>在对话框里识别，没有匹配上。这期间用户在另一个窗口里填好、又移除了，不能又加回待识别列表。</summary>
    /// <param name="when">storage 是任务去看的时候存储没有答复，记下来的只有路径。</param>
    [Theory]
    [InlineData("asking")]
    [InlineData("writing")]
    [InlineData("storage")]
    public async Task SourceRemovedMeanwhile_DoesNotComeBackAsUnmatched(string when)
    {
        Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "writing") _beforeWriting = ElsewhereAsync;
            else await ElsewhereAsync();
            return null;
        };
        if (when != "storage") await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("A.mp3"), options: null));
        else
        {
            var task = await SubmitAsync(At("A.mp3"));
            _storage.Alter = (path, found) => path == At("A.mp3") ? found with { State = PathState.Unknown } : found;
            _beforeWriting = ElsewhereAsync;
            await Runner.ExecuteTaskAsync(task, null);
            Assert.Null(_beforeWriting);
        }
        Assert.Empty(await RowsAsync());

        async Task ElsewhereAsync()
        {
            _storage.Alter = null;
            await StageAsync(At("A.mp3"), "用户自己填的");
            await RemoveAsync(At("A.mp3"));
        }
    }

    /// <summary>区分大小写的系统上，旁边只有大小写不一样的是另一首。正要写这一首的时候用户移除了那一首，说的不是它。</summary>
    /// <param name="isKnown">这一首本来就在待识别列表里，还在，存储不提供标识也看得出来。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeighbourThatDiffersInCaseRemovedMeanwhile_DoesNotStopThisOne(bool isKnown)
    {
        if (isKnown) Mount("none");
        await StageAsync(Write(At("song.mp3"), "另一首，早就登记过"), "另一首");
        if (File.Exists(At("Song.mp3"))) return; // 不区分大小写的系统上放不下两首
        Write(At("Song.mp3"), "这一首");
        if (isKnown) await IdentifyAsync(At("Song.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () => RemoveAsync(At("song.mp3"));
            return Task.FromResult<WorkMetadata?>(AudioWork("这一首", "1"));
        };
        await IdentifyAsync(At("Song.mp3"));
        Assert.Equal(["Song.mp3 = 这一首"], await RowsAsync());
    }

    /// <summary>识别的是库里原来的那一部，程序关着的时候从别处搬过来的。用户移除的是照新的名字另外填的，不是它，记录照样跟过去，还是原来的编号和资料。</summary>
    [Fact]
    public async Task WorkAlreadyInTheLibrary_FollowsWhateverWasRemovedThere()
    {
        var before = Write(Path.Combine(Folder + "-原来的", "O.mp3"), "作品");
        if (!FileIdentity.IsProof(FileIdentity.Read(before))) return; // 搬了家的只认标识
        Write(Path.Combine(Folder + "-原来的", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1") with { Links = [new Uri("https://example.invalid/works/1")] });
        await IdentifyAsync(before, isImported: true);
        await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Summary, "用户写的简介")));
        MoveFolder(before, At("A.mp3"));
        var task = await SubmitAsync(At("A.mp3"), isImported: true);
        _beforeWriting = async () =>
        {
            MoveFolder(At("A.mp3"), At("B.mp3"));
            await StageAsync(At("B.mp3"), "用户自己填的");
            await RemoveAsync(At("B.mp3"));
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = 作品"], await RowsAsync());
        Assert.Equal((1, "用户写的简介"), await Use<MediaDbContext>().RunAsync(async db => await db.Medias.SingleAsync() is var media ? (media.Id, media.Summary) : default));
    }

    /// <summary>移除、丢弃要在提交之前就记下。提交之后才记的话，正等着写库的旧任务会赶在中间，看不出来移除过。</summary>
    [Theory]
    [InlineData("unidentified")]
    [InlineData("pending")]
    [InlineData("imported")]
    public async Task Removal_IsKnownBeforeTheRecordIsGone(string what)
    {
        var song = Write(At("A.mp3"), "作品");
        if (what == "imported") await ImportAsync(song, "作品");
        else if (what == "pending") await StageAsync(song, "作品");
        else await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(song, options: null));
        var (discovery, isKnown) = (Root.GetRequiredService<SourceDiscovery>(), false);
        Assert.False(discovery.IsDismissedSince(song, 0));
        _beforeCommitting = () => isKnown = discovery.IsDismissedSince(song, 0);
        await RemoveAsync(song); // 有候选的先丢弃，第一次提交的是它
        Assert.True(isKnown);
    }

    /// <summary>用户移除、删掉的是原来叫这个名字的另一个，再把正在识别的改成它的名字。说的不是这一个，结果要留下。</summary>
    /// <param name="isWriting">已经问完了站点，正要写进库里。</param>
    /// <param name="identities">none 是存储不提供标识，两部的长度和修改时间又都一样，靠内容的样本分清。</param>
    /// <param name="isKnown">正在识别的本来就在待识别列表里，移除另一个的时候它的那一条不能也没有了。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, "none")]
    [InlineData(true, false, "none")]
    [InlineData(false, false, "none", true)]
    [InlineData(true, false, "none", true)]
    [InlineData(false, true, "none")]
    public async Task WorkRenamedToTheNameOfARemovedOne_IsStillRegistered(bool isWriting, bool isScan, string identities = "", bool isKnown = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var old = Write(At("B.mp3"), "旧作");
        await Task.Delay(20);
        File.SetLastWriteTimeUtc(Write(At("A.mp3"), "作品"), File.GetLastWriteTimeUtc(old));
        if (isKnown) await IdentifyAsync(At("A.mp3"));
        await StageAsync(old, "旧的");
        var task = await SubmitAsync(At("A.mp3"), isScan);
        Website.RespondAsync = async (_, _) =>
        {
            if (File.Exists(At("A.mp3")) && isWriting) _beforeWriting = ReplaceAsync;
            else if (File.Exists(At("A.mp3"))) await ReplaceAsync();
            return AudioWork("A", "1");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.True(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
        if (isKnown) Assert.Equal(1, (await ReadRowAsync(old)).Id);

        async Task ReplaceAsync()
        {
            await RemoveAsync(old);
            File.Delete(old);
            MoveFolder(At("A.mp3"), old);
        }
    }

    /// <summary>同上，原来叫这个名字的另一个删掉了，记录还在，跟不过去。那一条说的不是它，不动；用户这次选的也不能丢，留在自己的那一条上。</summary>
    /// <param name="isImported">原来叫这个名字的是入了库的，还是用户填好的候选。</param>
    [Theory]
    [InlineData("matched", true)]
    [InlineData("matched", false)]
    [InlineData("matched", false, true)]
    [InlineData("unmatched", true)]
    [InlineData("imported", false, true)]
    public async Task WorkRenamedToTheNameOfADeletedOne_BothAreKept(string answer, bool isScan, bool isImported = false)
    {
        if (!CanProve) return; // 看上去像是原来那一个改过标签
        var old = Write(At("B.mp3"), "另一部，早就在这里了");
        if (isImported) await ImportAsync(old, "另一部");
        else await StageAsync(old, "另一部");
        Write(At("A.mp3"), "作品");
        var task = await SubmitAsync(At("A.mp3"), isScan, answer == "imported");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                File.Delete(old);
                MoveFolder(At("A.mp3"), old);
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer(answer));
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([answer == "unmatched" ? "A.mp3 = " : "A.mp3 = A", "B.mp3 = 另一部"], await RowsAsync());
    }

    /// <summary>同上，在待识别列表里的，问站点的时候改成了那个名字。用户选的记在自己的那一条上，不能说成已经入了库。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownWorkRenamedToTheNameOfADeletedOne_KeepsWhatTheUserPicked(bool isImported)
    {
        if (!CanProve) return;
        var old = Write(At("B.mp3"), "另一部，早就在这里了");
        await ImportAsync(old, "另一部");
        Write(At("A.mp3"), "作品");
        await IdentifyAsync(At("A.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            if (File.Exists(At("A.mp3")))
            {
                File.Delete(old);
                MoveFolder(At("A.mp3"), old);
            }
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"), isImported: isImported);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = A", "B.mp3 = 另一部"], await RowsAsync());
        Assert.Contains("已放进待入库等你核对", ReadMessage(task));
    }

    /// <summary>
    /// 删掉了一个，又把登记过的改成它的名字。删掉的那一个没有匹配上、用户也没有动过的，记着的只有一个名字，要让开，不然原来的记录跟不过去，那里再识别一次，同一个文件就有了两条。
    /// 有结果的、用户改过类型的保持原样。
    /// </summary>
    /// <param name="how">watched 是监视着，told 是只处理一次改名的通知、之后不再核对，scan 是没有监视、之后扫描，written 是正要写进库里的时候改的。inside 开头的，它们在同名的文件夹里，改名的是文件夹。</param>
    /// <param name="old">删掉的那一个：没有匹配上，改过类型，还是有候选。</param>
    /// <param name="identities">none 是存储不提供标识。</param>
    [Theory]
    [InlineData("watched", "unmatched")]
    [InlineData("watched", "unmatched", "none")]
    [InlineData("watched", "changed")]
    [InlineData("watched", "matched")]
    [InlineData("scan", "unmatched")]
    [InlineData("scan", "changed")]
    [InlineData("scan", "matched")]
    [InlineData("written", "unmatched")]
    [InlineData("written", "changed")]
    [InlineData("inside, watched", "unmatched")]
    [InlineData("inside, watched", "changed")]
    [InlineData("inside, told", "unmatched")]
    [InlineData("inside, told", "unmatched", "none")]
    [InlineData("inside, told", "changed")]
    [InlineData("inside, told", "matched")]
    [InlineData("inside, scan", "unmatched")]
    [InlineData("inside, scan", "changed")]
    public async Task RenamedToTheNameOfAnUnmatchedOneThatIsGone_TheRecordFollows(string how, string old, string identities = "")
    {
        if (how is "scan" or "written" && !CanProve) return; // 没有收到通知的，要能证明是同一个
        if (identities.Length > 0) Mount(identities);
        var isInside = how.StartsWith("inside");
        string Name(string name) => isInside ? $"{name}/01.mp3" : $"{name}.mp3";
        var (first, second) = (Write(At(Name("A").Split('/')), "没有匹配上的，之后删掉了"), Write(At(Name("B").Split('/')), "作品"));
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(first, options: null));
        if (old == "matched") await StageAsync(first, "有结果的");
        if (old == "changed") await Use<SourceService>().RunAsync(async s => { await s.SetCategoryAsync(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync()), TopCategory.Game); return true; });
        if (how != "written") await StageAsync(second, "用户填的");
        if (how.EndsWith("watched")) await WatchAsync();
        if (how == "written")
        {
            Website.RespondAsync = (_, _) =>
            {
                _beforeWriting = () => { Rename(); return Task.CompletedTask; };
                return Task.FromResult(Answer("matched", "用户填的"));
            };
            await IdentifyAsync(second);
        }
        else Rename();
        var isGivingWay = old == "unmatched";
        var kept = $"{Name("A")} = {(old == "matched" ? "有结果的" : "")}";
        string[] expected = isGivingWay ? [$"{Name("A")} = 用户填的"] : [kept, $"{Name("B")} = 用户填的"];
        if (how.EndsWith("watched")) await FinishWatchingAsync(expected);
        if (how.EndsWith("told")) await Use<SourceService>().RunAsync(s => s.MoveAsync(At("B"), At("A"), default));
        if (how.EndsWith("scan")) await ScanAllAsync();
        Assert.Equal(expected, await SongsAsync());

        void Rename()
        {
            if (isInside) Directory.Delete(At("A"), recursive: true);
            else File.Delete(first);
            MoveFolder(isInside ? At("B") : second, isInside ? At("A") : first);
        }
    }

    /// <summary>歌曲自己的记录，文件夹也会登记。</summary>
    private async Task<string[]> SongsAsync() => [.. (await RowsAsync()).Where(row => row.Contains(".mp3"))];

    /// <summary>监视提交的识别也照常做，等记录成了这样，之后不再变，再停止监视。</summary>
    private async Task FinishWatchingAsync(params string[] expected)
    {
        try
        {
            await UntilAsync(async () =>
            {
                await ExecuteQueuedAsync();
                return (await SongsAsync()).SequenceEqual(expected);
            });
        }
        catch (OperationCanceledException) { Assert.Equal(expected, await SongsAsync()); }
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        await Monitor.StopAsync(Folder);
    }

    /// <summary>和没有匹配上的那一个互换了名字，它还在，两条都跟着走，不能当成用不着的去掉。</summary>
    /// <param name="isWatched">监视着，一步一步地换。一口气换完的，分不清是不是改标签的软件换上来的，见 <see cref="WatchedRenameTests.FileSavedByWayOfABackup_KeepsItsRecordInPlace"/>。不然是没有监视的时候换的，之后扫描。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwappedWithAnUnmatchedOne_BothRecordsFollow(bool isWatched)
    {
        var (first, second, away) = (Write(At("A.mp3"), "没有匹配上的"), Write(At("B.mp3"), "作品"), At("临时.mp3"));
        if (!CanProve) return; // 扫描时要能证明是哪一个
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(first, options: null));
        await StageAsync(second, "用户填的");
        if (isWatched)
        {
            await WatchAsync();
            MoveFolder(first, away);
            await UntilRowsAsync("B.mp3 = 用户填的", "临时.mp3 = ");
            MoveFolder(second, first);
            await UntilRowsAsync("A.mp3 = 用户填的", "临时.mp3 = ");
            MoveFolder(away, second);
            await FinishWatchingAsync("A.mp3 = 用户填的", "B.mp3 = ");
        }
        else
        {
            Move((first, away), (second, first), (away, second));
            await ScanAllAsync();
        }
        Assert.Equal(["A.mp3 = 用户填的", "B.mp3 = "], await RowsAsync());
        Assert.Equal(second, await Use<SourceService>().RunAsync(s => s.FindPathAsync(1, default))); // 没有匹配上的也还是原来的那一条
    }

    /// <summary>同上，只改了大小写：存储断开的时候换成了另一个文件，大小写也不一样，按新的登记了，之后又改回原来的写法。只有不区分大小写的系统上会这样。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RespelledLikeTheUnmatchedOneItReplaced_TheRecordFollows(bool isWatched)
    {
        Write(At("Song.mp3"), "没有匹配上的，之后换掉了");
        if (!File.Exists(At("SONG.mp3")) || !CanRespell()) return;
        Write(At("占着编号的.txt"), "有的系统马上又会用到删掉的那一个的编号");
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("Song.mp3"), options: null));
        File.Delete(At("Song.mp3"));
        Write(At("song.mp3"), "作品");
        await StageAsync(At("song.mp3"), "用户填的");
        Assert.Equal(["Song.mp3 = ", "song.mp3 = 用户填的"], await RowsAsync());
        if (isWatched) await WatchAsync();
        File.Move(At("song.mp3"), At("Song.mp3"));
        if (isWatched) await FinishWatchingAsync("Song.mp3 = 用户填的");
        else await ScanAllAsync();
        Assert.Equal(["Song.mp3 = 用户填的"], await SongsAsync());
    }

    /// <summary>以前的版本能照两种大小写把同一个登记两遍，只有不区分大小写的系统上会这样。正在重新识别其中一条，结果记在这一条上，多余的另一条去掉。</summary>
    /// <param name="isRemoved">用户在这期间移除了多余的那一条，这一条还在。不然是又换了一种写法。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileRegisteredTwice_KeepsTheOneThatIsIdentified(bool isRemoved)
    {
        Write(At("SONG.mp3"), "作品");
        if (!File.Exists(At("Song.mp3")) || !isRemoved && !CanRespell()) return;
        await IdentifyAsync(At("SONG.mp3"));
        var again = (await _storage.DescribeAsync(At("Song.mp3"), default)).Value!;
        await Use<MediaDbContext>().RunAsync(db =>
        {
            db.MediaSources.Add(again);
            return db.SaveChangesAsync();
        });
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                if (isRemoved) await RemoveAsync(At("Song.mp3"));
                else MoveFolder(At("SONG.mp3"), At("song.mp3"));
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("SONG.mp3"));
        Assert.Equal([isRemoved ? "SONG.mp3 = A" : "song.mp3 = A"], await RowsAsync());
    }

    /// <summary>刚写进去，用户就在另一个窗口里改过它。新的名字上又有了别的，跟不过去，也不能撤回。</summary>
    /// <param name="answer">见 <see cref="Answer"/>。没有匹配上的，改的是类别。</param>
    [Theory]
    [InlineData("matched")]
    [InlineData("imported")]
    [InlineData("unmatched")]
    public async Task RecordChangedRightAfterItWasWritten_IsKept(string answer)
    {
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer(answer));
        };
        var looking = _storage.PauseWhen("FindNewNameAsync", At("B.mp3"));
        var identifying = IdentifyAsync(At("A.mp3"), isImported: answer == "imported");
        await looking.Reached;
        Assert.Equal([answer == "unmatched" ? "A.mp3 = " : "A.mp3 = A"], await RowsAsync());
        if (answer == "imported") await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Summary, "用户写的简介")));
        else if (answer == "matched") await EditAsync("A", "用户改过的");
        else await Use<SourceService>().RunAsync(async s => { await s.SetCategoryAsync(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync()), TopCategory.Video); return true; });
        _storage.Alter = null;
        await StageAsync(At("B.mp3"), "用户自己填的");
        looking.Continue();
        await identifying;
        Assert.Equal([answer switch { "imported" => "A.mp3 = A", "matched" => "A.mp3 = 用户改过的", _ => "A.mp3 = " }, "B.mp3 = 用户自己填的"], await RowsAsync());
    }
}
