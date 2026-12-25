using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tags;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>页面打开之后，同一条记录又在另一个窗口里或者入库时变过。保存时只写用户改过的，写不进去时说明原因。</summary>
public sealed class EditedElsewhereTests : LibraryFixture
{
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<CreatorService> People => Use<CreatorService>();
    private ScopedOperation<TagMappingService> Mappings => Use<TagMappingService>();

    private Task<Tag> AddTagAsync(string name) => Use<MediaDbContext>().RunAsync(async db =>
    {
        var tag = new Tag { Name = name, TopTag = new TopTag { Name = $"{name}的分组" } };
        db.Tags.Add(tag);
        await db.SaveChangesAsync();
        return tag;
    });

    /// <summary>页面打开之后，监控看到文件写完了，更新了大小。用户改不了它，照样能保存，也不会把旧的写回去。移除之前的核对也不受影响。</summary>
    [Fact]
    public async Task Media_CanBeSavedAfterItsSizeWasUpdatedInTheBackground()
    {
        var album = Audio("album.mp3", "专辑");
        await SaveAsync(album);
        var media = Use<MediaService>();
        Task WriteAsync(int size) => Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Size, size)));
        var edit = (await media.LoadEditAsync(album.Id))!;
        await WriteAsync(6000);
        edit.Draft.Summary = "用户写了很久的简介";
        edit = await media.SaveEditAsync(edit);
        Assert.Equal(("用户写了很久的简介", 6000), (edit.Draft.Summary, (await media.LoadEditAsync(album.Id))!.Draft.Size));
        var removal = await media.BeginRemovalAsync(edit);
        await WriteAsync(7000);
        await media.ConfirmRemovalAsync(removal);
        Assert.Null(await media.LoadEditAsync(album.Id));
    }

    [Fact]
    public async Task Creator_KeepsWhatWasMergedMeanwhile()
    {
        var id = (await People.RunAsync(s => s.AddOrUpdateCreator(
            new Creator { Name = "本名", Types = [CreatorType.Author, CreatorType.Actor], AliasNames = ["旧名", "笔名"], Description = "旧介绍" }))).Id;
        var other = (await People.RunAsync(s => s.AddOrUpdateCreator(
            new Creator { Name = "马甲", Types = [CreatorType.Illustrator], AliasNames = ["别号"], DescriptionTranslated = "站点给的译文" }))).Id;
        Task<Creator?> ReadAsync() => People.RunAsync(s => s.GetCreatorAsync(id));
        static Creator Copy(Creator c) => new()
        {
            Id = c.Id,
            Name = c.Name,
            Types = [.. c.Types],
            AliasNames = [.. c.AliasNames],
            Description = c.Description,
            DescriptionTranslated = c.DescriptionTranslated
        };
        var shown = (await ReadAsync())!;
        await People.RunAsync(s => s.MergeCreatorsAsync(other, id));

        // 只改了介绍，合并进来的名字、职责和译文都要留着，否则下次入库又会多出一个“马甲”
        var edited = Copy(shown);
        edited.Description = "新介绍";
        await People.RunAsync(s => s.FindAndUpdateCreatorAsync(edited, shown));
        var saved = (await ReadAsync())!;
        Assert.Equal(("新介绍", "站点给的译文"), (saved.Description, saved.DescriptionTranslated));
        Assert.Equal(["旧名", "笔名", "别号", "马甲"], saved.AliasNames);
        Assert.Equal([CreatorType.Author, CreatorType.Actor, CreatorType.Illustrator], saved.Types);

        // 接着在同一个页面上加一个、去掉一个
        (shown, edited) = (edited, Copy(edited));
        edited.AliasNames = ["笔名", "新名"];
        edited.Types = [CreatorType.Author, CreatorType.Director];
        await People.RunAsync(s => s.FindAndUpdateCreatorAsync(edited, shown));
        saved = (await ReadAsync())!;
        Assert.Equal(["笔名", "别号", "马甲", "新名"], saved.AliasNames);
        Assert.Equal([CreatorType.Author, CreatorType.Illustrator, CreatorType.Director], saved.Types);
        Assert.Equal("新介绍", saved.Description);

        // 没有在别处改过时，顺序以用户的为准，清空的内容也照写
        (shown, edited) = (saved, Copy(saved));
        edited.AliasNames.Reverse();
        edited.Description = "";
        await People.RunAsync(s => s.FindAndUpdateCreatorAsync(edited, shown));
        saved = (await ReadAsync())!;
        Assert.Equal(["新名", "马甲", "别号", "笔名"], saved.AliasNames);
        Assert.Equal("", saved.Description);
    }

    [Fact]
    public async Task Circle_KeepsWhatWasAddedByAnImport()
    {
        var shown = await People.RunAsync(s => s.AddOrUpdateCircle(new Circle { Name = "社团" }));
        await People.RunAsync(s => s.AddOrUpdateCircle(new Circle { Name = "社团", AliasNames = ["Circle"], Description = "站点上的介绍" }));
        await People.RunAsync(s => s.FindAndUpdateCircleAsync(new Circle { Name = "社团", Description = "", DescriptionTranslated = "手写的译文" }, shown));
        var saved = (await People.RunAsync(s => s.GetCircleAsync(shown.Id)))!;
        Assert.Equal(("站点上的介绍", "手写的译文", "Circle"), (saved.Description, saved.DescriptionTranslated, Assert.Single(saved.AliasNames)));
    }

    [Fact]
    public async Task Tag_KeepsTheNewNameAndGroup()
    {
        var tags = Use<TagService>();
        var shown = await AddTagAsync("旧标签");
        var (group, old) = ((await AddTagAsync("别的")).TopTag, shown.TopTag);
        await tags.RunAsync(s => s.UpdateTagAsync(new Tag { Name = "新标签", TopTag = group }, shown));
        await tags.RunAsync(s => s.RemoveTopTagAsync(old)); // 页面上显示的那个分组也不在了，这次没有改它，不影响保存
        await tags.RunAsync(s => s.UpdateTagAsync(new Tag { Name = "旧标签", TopTag = old, Description = "只改了描述" }, shown));
        var saved = tags.Run(s => s.GetTagById(shown.Id))!;
        Assert.Equal(("新标签", group.Id, "只改了描述"), (saved.Name, saved.TopTag.Id, saved.Description));
        Assert.Contains("分组已经被删除", (await Assert.ThrowsAsync<MediaConflictException>(() =>
            tags.RunAsync(s => s.UpdateTagAsync(new Tag { Name = "新标签", TopTag = old }, saved)))).Message);
    }

    [Fact]
    public async Task Mapping_IsNotTurnedOnAgainByEditingItsDescription()
    {
        var tag = await AddTagAsync("治愈");
        var shown = await Mappings.RunAsync(s => s.AddMappingAsync("癒し", tag.Id));
        TagMapping Edit(Action<TagMapping> change)
        {
            var edited = new TagMapping { SourceName = shown.SourceName, TargetTagId = shown.TargetTagId };
            change(edited);
            return edited;
        }
        // 两个窗口都停用它，结果就是停用，不是停用再启用
        for (var i = 0; i < 2; i++) await Mappings.RunAsync(s => s.SetMappingActiveAsync(shown.Id, false));
        await Mappings.RunAsync(s => s.UpdateMappingAsync(Edit(m => m.Description = "说明"), shown));
        var saved = await Use<MediaDbContext>().RunAsync(db => db.TagMappings.AsNoTracking().SingleAsync());
        Assert.Equal(("说明", false, "癒し"), (saved.Description, saved.IsActive, saved.SourceName));

        await Mappings.RunAsync(s => s.AddMappingAsync("泣ける", tag.Id));
        async Task<string> RefusedAsync(Func<TagMappingService, Task> save) => (await Assert.ThrowsAsync<MediaConflictException>(() => Mappings.RunAsync(save))).Message;
        Assert.Equal("“泣ける”已经有别的映射了，没有保存。", await RefusedAsync(s => s.UpdateMappingAsync(Edit(m => m.SourceName = "泣ける"), shown)));
        Assert.Equal("“泣ける”已经有映射了，没有添加。", await RefusedAsync(s => s.AddMappingAsync("泣ける", tag.Id)));
        await Mappings.RunAsync(s => s.DeleteMappingAsync(shown.Id));
        Assert.Equal("这条映射已经被删除，没有保存。", await RefusedAsync(s => s.UpdateMappingAsync(Edit(m => m.Priority = 1), shown)));
        Assert.Equal("这条映射已经被删除，没有保存。", await RefusedAsync(s => s.SetMappingActiveAsync(shown.Id, true)));
    }

    [Fact]
    public async Task CleaningUnusedMappings_KeepsTheOnesUsedMeanwhile()
    {
        var tag = await AddTagAsync("治愈");
        var ids = new List<int>();
        foreach (var name in new[] { "癒し", "泣ける", "没有列出来的" }) ids.Add((await Mappings.RunAsync(s => s.AddMappingAsync(name, tag.Id))).Id);
        await Use<MediaDbContext>().RunAsync(db => db.TagMappings.Where(m => m.Id == ids[0]).ExecuteUpdateAsync(set => set.SetProperty(m => m.HitCount, 1)));
        Assert.Equal(1, await Mappings.RunAsync(s => s.RemoveUnusedAsync(ids[..2])));
        Assert.Equal([ids[0], ids[2]], await Use<MediaDbContext>().RunAsync(db => db.TagMappings.Select(m => m.Id).Order().ToListAsync()));
    }

    [Theory]
    [InlineData(true, "这个收藏夹已经被删除，没有收藏。")]
    [InlineData(false, "这部作品已经被移除，没有收藏。")]
    public async Task Favorite_ReportsWhatIsGone(bool favorite, string reason)
    {
        var album = Audio("专辑.mp3", "专辑");
        await SaveAsync(album);
        var target = new Favorite { Name = "想听" };
        await Use<FavoriteService>().RunAsync(s => s.AddFavoriteAsync(target));
        if (favorite) await Use<FavoriteService>().RunAsync(s => s.RemoveFavoriteAsync(target.Id));
        else await Use<MediaService>().RunAsync(s => s.RemoveMediaAsync(album.Id));
        Assert.Equal(reason, (await Assert.ThrowsAsync<MediaConflictException>(() =>
            Use<FavoriteService>().RunAsync(s => s.AddMediaToFavoriteAsync(target.Id, album.Id)))).Message);
        if (!favorite)
            Assert.Equal("已经有名为“想听”的收藏夹了。", (await Assert.ThrowsAsync<MediaConflictException>(() =>
                Use<FavoriteService>().RunAsync(s => s.AddFavoriteAsync(new Favorite { Name = "想听" })))).Message);
    }
}
