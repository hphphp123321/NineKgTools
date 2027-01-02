using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>认错的作品整体换掉：站点资料全部更新，用户自己的来源、入口、收藏和关联留下，替换前说清会失去什么。</summary>
public class MediaReplacementTests : LibraryFixture
{
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<MediaService> Media => Use<MediaService>();
    private ScopedOperation<FilesService> Files => Use<FilesService>();
    private Task<MediaBase> ReadAsync(int id) => Media.RunAsync(async s => (await s.GetMediaAsync(id))!);

    // 图片在入库后下载。每个地址回一份不同的内容，不访问网络。
    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        var images = new WebsiteResponses { Reply = (uri, _) => Task.FromResult(uri.AbsoluteUri) };
        services.RemoveAll<HttpService>();
        services.AddSingleton<HttpService>(_ => new OfflineWebsiteHttp(config, images));
    }

    private static WorkCreator Person(string name) => new(name, [], [], null, null, null);

    private static WorkMetadata Sequel => AudioWork("月下旅馆 II", "2") with
    {
        Details = new WorkDetails.Audio([Person("旧作者")], [Person("旧配音")], [], [], []),
        Summary = "续作的简介",
        Description = "<p>续作的描述</p>",
        Circle = new WorkCircle("旧社团", [], null, null, null),
        AliasTitles = ["Inn 2"],
        Rating = 4,
        ReleaseDate = new DateTime(2024, 5, 1),
        Links = [new("https://shop.invalid/作品/2")], // 库里存的是转义后的写法，没有改过就不能算手工修改
        Poster = new WorkImage("", new("https://images.invalid/2.jpg"), null, null, 0, 0),
        Pictures = [new WorkImage("", new("https://images.invalid/2-1.jpg"), null, null, 0, 0)]
    };

    private static WorkMetadata Original => AudioWork("月下旅馆", "1") with
    {
        Details = new WorkDetails.Audio([Person("新作者")], [], [], [Person("新插画")], []),
        Summary = "本作的简介",
        Circle = new WorkCircle("新社团", [], null, null, null),
        Links = [new("https://shop.invalid/work/1")],
        Poster = new WorkImage("", new("https://images.invalid/1.jpg"), null, null, 0, 0)
    };

    /// <summary>先把来源识别成续作并入库，返回媒体编号。</summary>
    private async Task<int> ImportWrongWorkAsync(Func<MediaDraft, MediaDraft>? beforeImport = null)
    {
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.ExternalId == "1" ? Original : Sequel);
        var path = Source("月下旅馆.mp3").FullPath;
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s => s.IdentifyAsync(path)));
        return await Files.RunAsync(s => s.CommitAsync(beforeImport?.Invoke(match.Draft) ?? match.Draft));
    }

    private async Task<MediaDraft> IdentifyAgainAsync(string id = "1")
    {
        var path = Path.Combine(Folder, "月下旅馆.mp3");
        return (await Files.RunAsync(s => s.IdentifyForPreviewAsync(path, IdentificationOptions.CreateManual("Test", id)))).Draft!;
    }

    private async Task<MediaEdit> EditAsync(int id, Action<MediaBase> change)
    {
        var edit = (await Media.LoadEditAsync(id))!;
        change(edit.Draft);
        return await Media.SaveEditAsync(edit);
    }

    [Fact]
    public async Task Replacement_SwapsAllSiteDataAndKeepsWhatBelongsToTheUser()
    {
        var id = await ImportWrongWorkAsync();
        await SaveAsync(Audio("related.mp3", "相关作品"));
        var related = await Database.RunAsync(db => db.Medias.Where(m => m.Title == "相关作品").Select(m => m.Id).SingleAsync());
        await Media.RunAsync(s => s.UpdateRelatedMediasAsync(id, [related], []));
        await Use<FavoriteService>().RunAsync(s => s.AddMediaToFavoriteAsync(1, id));
        var entry = Path.Combine(Folder, "月下旅馆.mp3");
        await Database.RunAsync(db => db.MediaSources.Where(s => s.MediaBase!.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, "我选的入口.mp3")));
        var before = await ReadAsync(id);

        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.Equal(("月下旅馆 II", "月下旅馆"), (replacement.CurrentTitle, replacement.Title));
        await Media.ConfirmReplacementAsync(replacement);

        var after = Assert.IsType<AudioMedia>(await ReadAsync(id));
        Assert.Equal(("月下旅馆", "本作的简介", "新社团"), (after.Title, after.Summary, after.Circle!.Name));
        Assert.Equal("https://shop.invalid/work/1", Assert.Single(after.Links).AbsoluteUri);
        Assert.Equal("https://images.invalid/1.jpg", after.Poster!.Url!.AbsoluteUri);
        // 新作品没有的内容也要清掉，不能留下另一部作品的资料。
        Assert.Equal(("", 0f, null), (after.Description, after.Rating, after.ReleaseDate));
        Assert.Empty(after.AliasTitles);
        Assert.Empty(after.Pictures);
        Assert.Empty(after.VoiceActors!);
        Assert.Equal(["新作者", "新插画"], after.Creators.Select(c => c.Name).Order());

        Assert.Equal((before.Source!.Id, entry, "我选的入口.mp3"), (after.Source!.Id, after.Source.FullPath, after.Source.EntryFilePath));
        Assert.Equal(before.StoreDate, after.StoreDate);
        Assert.Equal(1, Assert.Single(after.Favorites).Id);
        Assert.Equal(related, Assert.Single(after.RelatedMedias).Id);
        Assert.Equal(id, Assert.Single((await ReadAsync(related)).RelatedMedias).Id);
    }

    [Fact]
    public async Task Changes_PutManualEditsFirstAndLeaveOutWhatIsTheSame()
    {
        var id = await ImportWrongWorkAsync();
        var untouched = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.True(untouched.KnowsEdits);
        Assert.All(untouched.Changes, c => Assert.False(c.IsEdited, c.Name));

        await EditAsync(id, m => { m.Summary = "我写的感想"; m.AliasTitles = [.. m.AliasTitles, "月旅2"]; m.Rating = 5; });
        var changes = (await Media.BeginReplacementAsync(await IdentifyAgainAsync())).Changes;
        Assert.Equal(["别名", "评分", "简介"], changes.Where(c => c.IsEdited).Select(c => c.Name));
        Assert.Equal(["别名", "评分", "简介"], changes.Take(3).Select(c => c.Name));
        Assert.Equal(new ReplacedField("简介", "我写的感想", "本作的简介", true), changes[2]);
        Assert.Equal("续作的描述", changes.Single(c => c.Name == "详细描述").Before);
        Assert.Equal("作者 旧作者；配音 旧配音", changes.Single(c => c.Name == "创作者").Before);
        // 类型没有变，其他信息原来就空着。
        Assert.DoesNotContain(changes, c => c.Name is "类型" or "其他信息");
    }

    private const string Alike = "文字相同，换行、空格或格式不同";
    private static readonly string Long = string.Concat(Enumerable.Repeat("月下的旅馆。", 40));

    /// <summary>预览会去掉格式、合并换行、只取一段。看起来一样也可能不同，列不列只看实际写入的值。</summary>
    public static TheoryData<string, string, string, string, string> HiddenByThePreview => new()
    {
        { "简介", "月下旅馆 <个人笔记>", "月下旅馆", "月下旅馆 <个人笔记>", "月下旅馆" },
        { "简介", "第一行\n第二行", "第一行 第二行", "第一行 第二行", Alike },
        { "简介", $"{Long}我的笔记", Long, "…馆。月下的旅馆。月下的旅馆。月下的旅馆。我的笔记", "…馆。月下的旅馆。月下的旅馆。月下的旅馆。" },
        { "详细描述", "<p>重点</p>", "<p><strong>重点</strong></p>", "重点", Alike },
        { "详细描述", "<p>说明 <个人笔记></p>", "<p>说明</p>", "说明 <个人笔记>", "说明" },
        { "详细描述", "<img src=\"https://images.invalid/note.png\">", "", "（没有文字，只有图片或格式）", "" }
    };

    [Theory]
    [MemberData(nameof(HiddenByThePreview))]
    public async Task EditsThePreviewWouldHide_AreListedBeforeConfirming(string name, string mine, string theirs, string before, string after)
    {
        var id = await ImportWrongWorkAsync();
        await EditAsync(id, m => { if (name == "简介") m.Summary = mine; else m.Description = mine; });
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(name == "简介"
            ? Original with { Summary = theirs } : Original with { Description = theirs });
        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.Equal(new ReplacedField(name, before, after, true), Assert.Single(replacement.Changes, c => c.IsEdited));

        // 只核对，不确认，原来写的一个字都不变。
        var current = await ReadAsync(id);
        Assert.Equal(mine, name == "简介" ? current.Summary : current.Description);
        Assert.False(await Database.RunAsync(db => db.Circles.AnyAsync(c => c.Name == "新社团")));
    }

    [Fact]
    public async Task ValuesTheDisplayRoundsOff_AreListedWithTheDifferenceVisible()
    {
        var id = await ImportWrongWorkAsync();
        await EditAsync(id, m => (m.Rating, m.AliasTitles, m.ReleaseDate) = (4.52f, ["甲、乙"], new DateTime(2024, 5, 1)));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Original with
        {
            Rating = 4.48f,
            AliasTitles = ["甲", "乙"],
            ReleaseDate = new DateTime(2024, 5, 1, 16, 0, 0)
        });
        var changes = (await Media.BeginReplacementAsync(await IdentifyAgainAsync())).Changes;
        Assert.Equal(new ReplacedField("评分", "4.52", "4.48", true), changes.Single(c => c.Name == "评分"));
        Assert.Equal(new ReplacedField("别名", "甲、乙", Alike, true), changes.Single(c => c.Name == "别名"));
        Assert.Equal(new ReplacedField("发行日期", "2024-05-01", "2024-05-01 16:00:00", false), changes.Single(c => c.Name == "发行日期"));
        Assert.Equal("换成新作品的封面", changes.Single(c => c.Name == "封面").After);
    }

    [Fact]
    public async Task ValuesThatStayTheSame_AreNotReported()
    {
        await Database.RunAsync(async db =>
        {
            var group = new TopTag { Name = "分类" };
            db.AddRange(new Tag { Name = "甲", TopTag = group }, new Tag { Name = "乙", TopTag = group });
            await db.SaveChangesAsync();
        });
        var stored = Sequel with
        {
            Summary = "第一行\r\n第二行",
            Details = new WorkDetails.Audio([Person("旧作者")], [Person("配音一"), Person("配音二")], [], [], []),
            Tags = [new("甲", null, null), new("乙", null, null)],
            Links = [new("https://shop.invalid/作品/2")],
            Infos = ImmutableDictionary.CreateRange(new Dictionary<string, string> { ["音轨"] = "双声道", ["时长"] = "一小时" })
        };
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(stored);
        var path = Source("月下旅馆.mp3").FullPath;
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s => s.IdentifyAsync(path)));
        var id = await Files.RunAsync(s => s.CommitAsync(match.Draft));
        // 换行符只是写法不同，不算手工修改。
        await EditAsync(id, m => m.Summary = m.Summary.ReplaceLineEndings("\n"));
        await Database.RunAsync(async db =>
        {
            (await db.Circles.SingleAsync()).AliasNames = ["Old Circle"];
            (await db.Creators.SingleAsync(c => c.Name == "旧作者")).AliasNames = ["Old Writer"];
            await db.SaveChangesAsync();
        });

        // 另一个站点给出同样的资料：顺序不同，社团和作者用了库里已经记下的别名。
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(stored with
        {
            ExternalId = "1",
            Title = "月下旅馆",
            Circle = new WorkCircle("Old Circle", [], null, null, null),
            Details = new WorkDetails.Audio([Person("Old Writer")], [Person("配音二"), Person("配音一")], [], [], []),
            Tags = [new("乙", null, null), new("甲", null, null)],
            Links = [new("https://shop.invalid/%E4%BD%9C%E5%93%81/2")]
        });
        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.Equal(new ReplacedField("标题", "月下旅馆 II", "月下旅馆", false), Assert.Single(replacement.Changes));

        // 确认之后也确实还是原来那些记录。
        var before = Assert.IsType<AudioMedia>(await ReadAsync(id));
        await Media.ConfirmReplacementAsync(replacement);
        var after = Assert.IsType<AudioMedia>(await ReadAsync(id));
        Assert.Equal(before.Circle!.Id, after.Circle!.Id);
        Assert.Equal(before.Creators.Select(c => c.Id).Order(), after.Creators.Select(c => c.Id).Order());
        Assert.Equal(before.Tags.Select(t => t.Id).Order(), after.Tags.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task EditsMadeOutsideTheEditor_AreRecognizedToo()
    {
        var id = await ImportWrongWorkAsync();
        var creators = Use<CreatorService>();
        var guest = await creators.RunAsync(s => s.CreateCreatorAsync("客串"));
        await creators.RunAsync(s => s.UpdateCreatorMediasAsync(guest.Id, [id], []));
        // 给社团改名不是修改这部作品。
        await Database.RunAsync(db => db.Circles.ExecuteUpdateAsync(set => set.SetProperty(c => c.Name, "改过名的社团")));
        var changes = (await Media.BeginReplacementAsync(await IdentifyAgainAsync())).Changes;
        Assert.Contains("其他 客串", Assert.Single(changes, c => c.IsEdited).Before);
        Assert.Equal("改过名的社团", changes.Single(c => c.Name == "社团").Before);
    }

    [Fact]
    public async Task TitleChosenBeforeImport_CountsAsAnEditButTheSitesOwnDoesNot()
    {
        await ImportWrongWorkAsync(draft => { draft.Preview.Title = "我取的名字"; return draft; });
        var title = (await Media.BeginReplacementAsync(await IdentifyAgainAsync())).Changes[0];
        Assert.Equal(("标题", "我取的名字", true), (title.Name, title.Before, title.IsEdited));
    }

    [Fact]
    public async Task ManuallyAddedWork_IsEntirelyTheUsersOwn_AndOldRecordsAreUnknown()
    {
        var path = Source("月下旅馆.mp3").FullPath;
        var target = await Files.RunAsync(s => s.BeginManualAddAsync(path));
        var id = await Files.RunAsync(s => s.CommitAsync(target.CreateDraft("手工添加", TopCategory.Audio, summary: "手写简介")));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Original);
        var manual = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.Equal(["标题", "简介"], manual.Changes.Where(c => c.IsEdited).Select(c => c.Name));

        await Database.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE Medias SET SiteValues = NULL WHERE Id = {id}"));
        var unknown = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.False(unknown.KnowsEdits);
        Assert.All(unknown.Changes, c => Assert.False(c.IsEdited));
        Assert.Equal(manual.Changes.Count, unknown.Changes.Count);

        // 换过一次之后就有了站点原值，下次能分得出来。
        await Media.ConfirmReplacementAsync(unknown);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Sequel);
        var next = await Media.BeginReplacementAsync(await IdentifyAgainAsync("2"));
        Assert.True(next.KnowsEdits);
        Assert.All(next.Changes, c => Assert.False(c.IsEdited, c.Name));
    }

    [Fact]
    public async Task FillingBlanks_DoesNotTurnSiteDataIntoEdits()
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Sequel with { Summary = "", Rating = 0 });
        var path = Source("月下旅馆.mp3").FullPath;
        var first = Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s => s.IdentifyAsync(path)));
        await Files.RunAsync(s => s.CommitAsync(first.Draft));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.ExternalId == "1" ? Original : Sequel);
        await Files.RunAsync(async s => await s.CommitAsync(await IdentifyAgainAsync("2")));

        var changes = (await Media.BeginReplacementAsync(await IdentifyAgainAsync())).Changes;
        Assert.Equal("续作的简介", changes.Single(c => c.Name == "简介").Before);
        Assert.All(changes, c => Assert.False(c.IsEdited, c.Name));
    }

    [Fact]
    public async Task DifferentType_ReplacesTheTypeSpecificDataAsWell()
    {
        var id = await ImportWrongWorkAsync();
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(SampleWork(TopCategory.Video, "1") with
        {
            Details = new WorkDetails.Video(12, [new WorkCircle("制作公司", [], null, null, null)], [Person("导演")], [], [], [], [])
        });
        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.Equal(new ReplacedField("类型", "音频 · 其他音频", $"视频 · {replacement.Work.Category.Name}", false),
            replacement.Changes.Single(c => c.Name == "类型"));
        await Media.ConfirmReplacementAsync(replacement);

        var video = Assert.IsType<VideoMedia>(await ReadAsync(id));
        Assert.Equal((12, "制作公司", "导演"), (video.Episodes, Assert.Single(video.Makers!).Name, Assert.Single(video.Directors!).Name));
        Assert.Equal("导演", Assert.Single(video.Creators).Name);
        Assert.False(await Database.RunAsync(db => db.Set<AudioMedia>().AnyAsync(m => m.Id == id)));
        Assert.Equal(1, await Database.RunAsync(db => db.Medias.CountAsync()));
    }

    [Theory]
    [InlineData("edited")]
    [InlineData("removed")]
    [InlineData("title")]
    public async Task Conflicts_LeaveTheRecordUntouched(string conflict)
    {
        var id = await ImportWrongWorkAsync();
        if (conflict == "title") await SaveAsync(Audio("other.mp3", "月下旅馆"));
        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        if (conflict == "edited") await EditAsync(id, m => m.Summary = "刚在另一个窗口写的");
        if (conflict == "removed") await Media.RunAsync(s => s.RemoveMediaAsync(id));
        var error = await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmReplacementAsync(replacement));

        if (conflict == "removed")
        {
            Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
            return;
        }
        var current = await ReadAsync(id);
        Assert.Equal(("月下旅馆 II", conflict == "edited" ? "刚在另一个窗口写的" : "续作的简介"), (current.Title, current.Summary));
        Assert.False(await Database.RunAsync(db => db.Circles.AnyAsync(c => c.Name == "新社团")));
        if (conflict != "title") return;

        // 改个标题就能继续，不用重新查询。
        Assert.Contains("月下旅馆", error.Message);
        replacement.Title = "月下旅馆（本作）";
        Assert.Equal("月下旅馆（本作）", (await Media.ConfirmReplacementAsync(replacement)).Draft.Title);
    }

    [Theory]
    [InlineData("tag")]
    [InlineData("circle")]
    [InlineData("creator")]
    public async Task RenamedWhileConfirming_IsCheckedAgainInsteadOfSilentlyDropped(string what)
    {
        await Database.RunAsync(async db =>
        {
            db.Add(new Tag { Name = "甲", TopTag = new TopTag { Name = "分类" } });
            await db.SaveChangesAsync();
        });
        var id = await ImportWrongWorkAsync();
        await EditAsync(id, m => m.Summary = "我写的感想");
        // 两部作品的标签、社团和作者相同，预览里不会列出它们。
        var same = Original with { Circle = Sequel.Circle, Details = Sequel.Details, Tags = [new("甲", null, null)] };
        await Database.RunAsync(async db =>
        {
            (await db.Medias.Include(m => m.Tags).SingleAsync(m => m.Id == id)).Tags.Add(await db.Tags.SingleAsync());
            await db.SaveChangesAsync();
        });
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(same);
        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.DoesNotContain(replacement.Changes, c => c.Name is "标签" or "社团" or "创作者");
        var before = await ReadAsync(id);

        await Database.RunAsync(db => what switch
        {
            "tag" => db.Tags.ExecuteUpdateAsync(set => set.SetProperty(t => t.Name, "乙")),
            "circle" => db.Circles.ExecuteUpdateAsync(set => set.SetProperty(c => c.Name, "改过名的社团")),
            _ => db.Creators.Where(c => c.Name == "旧作者").ExecuteUpdateAsync(set => set.SetProperty(c => c.Name, "改过名的作者"))
        });
        var error = await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmReplacementAsync(replacement));
        Assert.Contains("再核对一次", error.Message);
        var after = await ReadAsync(id);
        Assert.Equal(("我写的感想", before.Title), (after.Summary, after.Title));
        Assert.Equal(before.Tags.Select(t => t.Id), after.Tags.Select(t => t.Id));
        Assert.Equal((before.Circle!.Id, 1), (after.Circle!.Id, await Database.RunAsync(db => db.Circles.CountAsync())));
        Assert.Equal(before.Creators.Select(c => c.Id).Order(), after.Creators.Select(c => c.Id).Order());

        // 重新核对时会列出真正的变化，看过之后才能继续。
        var again = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        Assert.Contains(again.Changes, c => c.Name == what switch { "tag" => "标签", "circle" => "社团", _ => "创作者" });
        await Media.ConfirmReplacementAsync(again);
    }

    [Fact]
    public async Task FavoritesChangedWhileConfirming_AreKeptNotReported()
    {
        var id = await ImportWrongWorkAsync();
        var replacement = await Media.BeginReplacementAsync(await IdentifyAgainAsync());
        await Use<FavoriteService>().RunAsync(s => s.AddMediaToFavoriteAsync(1, id));
        await Media.ConfirmReplacementAsync(replacement);
        Assert.Single((await ReadAsync(id)).Favorites);
    }
}
