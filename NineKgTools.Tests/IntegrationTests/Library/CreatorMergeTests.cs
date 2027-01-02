using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class CreatorMergeTests : LibraryFixture
{
    private ScopedOperation<CreatorService> People => Root.GetRequiredService<ScopedOperation<CreatorService>>();

    private static Creator Person(string name, params CreatorType[] types) => new() { Name = name, Types = [.. types] };

    private async Task<int> IdOf(string name)
    {
        using var scope = Root.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MediaDbContext>().Creators
            .Where(c => c.Name == name).Select(c => c.Id).SingleAsync();
    }

    /// <summary>和详情页一样保存：打开时的内容留一份，改过的另外提交。</summary>
    private async Task EditAsync(int id, Action<Creator> change)
    {
        var shown = (await People.RunAsync(s => s.GetCreatorAsync(id)))!;
        var edited = new Creator { Name = shown.Name, Types = shown.Types, AliasNames = shown.AliasNames };
        change(edited);
        await People.RunAsync(s => s.FindAndUpdateCreatorAsync(edited, shown));
    }

    [Fact]
    public async Task Import_KeepsMaintainedNameAliasesAndDescription()
    {
        var first = Audio("A.mp3", "第一部");
        first.VoiceActors = [Person("声优甲", CreatorType.VoiceActor)];
        await SaveAsync(first);
        var id = await IdOf("声优甲");
        await EditAsync(id, c => (c.AliasNames, c.Description) = (["艺名", "旧名"], "手工填写的介绍"));

        // 站点资料只有名字。第二部作品按别名匹配到同一人，并带来新的职责。
        var second = Audio("B.mp3", "第二部");
        second.VoiceActors = [Person("艺名", CreatorType.VoiceActor)];
        second.Musicians = [Person("声优甲", CreatorType.Musician)];
        await SaveAsync(second);

        var creator = (await People.RunAsync(s => s.GetCreatorAsync(id)))!;
        Assert.Equal("声优甲", creator.Name);
        Assert.Equal(["艺名", "旧名"], creator.AliasNames);
        Assert.Equal("手工填写的介绍", creator.Description);
        Assert.Equal([CreatorType.VoiceActor, CreatorType.Musician], creator.Types);
        using var scope = Root.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<MediaDbContext>().Creators.CountAsync());
    }

    [Fact]
    public async Task DetailSave_CanRemoveAType()
    {
        var media = Audio("A.mp3", "作品");
        media.VoiceActors = [Person("多面手", CreatorType.VoiceActor, CreatorType.Musician)];
        await SaveAsync(media);
        var id = await IdOf("多面手");
        await EditAsync(id, c => c.Types = [CreatorType.VoiceActor]);
        Assert.Equal([CreatorType.VoiceActor], (await People.RunAsync(s => s.GetCreatorAsync(id)))!.Types);
    }

    [Fact]
    public async Task Merge_MovesRolesDirectLinksAndTextAuthorship()
    {
        var shared = Audio("A.mp3", "合作");
        shared.VoiceActors = [Person("本名", CreatorType.VoiceActor), Person("马甲", CreatorType.VoiceActor)];
        var solo = Audio("B.mp3", "单独");
        solo.VoiceActors = [Person("马甲", CreatorType.VoiceActor)];
        solo.Illustrators = [Person("马甲", CreatorType.Illustrator)];
        var book = new TextMedia
        {
            Title = "小说", Category = StaticCategories.Novel, Source = Source("C.txt"),
            Author = Person("马甲", CreatorType.Author)
        };
        await SaveAsync(shared);
        await SaveAsync(solo);
        await SaveAsync(book);
        var (target, source) = (await IdOf("本名"), await IdOf("马甲"));
        await EditAsync(source, c => (c.AliasNames, c.Description) = (["别号"], "只有马甲有介绍"));

        await People.RunAsync(s => s.MergeCreatorsAsync(source, target));

        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        var creator = await db.Creators.AsNoTracking().SingleAsync();
        Assert.Equal(target, creator.Id);
        Assert.Equal("本名", creator.Name);
        Assert.Equal(new[] { "马甲", "别号" }.Order(), creator.AliasNames.Order());
        Assert.Equal("只有马甲有介绍", creator.Description);
        Assert.Equal([CreatorType.VoiceActor, CreatorType.Illustrator, CreatorType.Author], creator.Types);

        var audios = await db.Audios.AsNoTracking().Include(a => a.VoiceActors).Include(a => a.Illustrators)
            .Include(a => a.Creators).ToDictionaryAsync(a => a.Title);
        Assert.Equal(target, Assert.Single(audios["合作"].VoiceActors!).Id);
        Assert.Equal(target, Assert.Single(audios["合作"].Creators).Id);
        Assert.Equal(target, Assert.Single(audios["单独"].VoiceActors!).Id);
        Assert.Equal(target, Assert.Single(audios["单独"].Illustrators!).Id);
        Assert.Equal(target, Assert.Single(audios["单独"].Creators).Id);
        var text = await db.Texts.AsNoTracking().Include(t => t.Author).Include(t => t.Creators).SingleAsync();
        Assert.Equal(target, text.Author!.Id);
        Assert.Equal(target, Assert.Single(text.Creators).Id);
    }

    [Fact]
    public async Task Merge_RejectsSelfAndMissingCreators()
    {
        var media = Audio("A.mp3", "作品");
        media.VoiceActors = [Person("甲", CreatorType.VoiceActor)];
        await SaveAsync(media);
        var id = await IdOf("甲");
        await Assert.ThrowsAsync<MediaConflictException>(() => People.RunAsync(s => s.MergeCreatorsAsync(id, id)));
        await Assert.ThrowsAsync<MediaConflictException>(() => People.RunAsync(s => s.MergeCreatorsAsync(id, id + 100)));
        Assert.NotNull(await People.RunAsync(s => s.GetCreatorAsync(id)));
    }

    [Fact]
    public async Task Deleting_UnlinksTheWorksInsteadOfFailing()
    {
        var text = new TextMedia
        {
            Title = "小说",
            Source = Source("A.txt"),
            Category = StaticCategories.Novel,
            Circle = new Circle { Name = "社团甲" },
            Author = Person("作者甲", CreatorType.Author)
        };
        await SaveAsync(text);
        var audio = Audio("B.mp3", "音声");
        (audio.Circle, audio.VoiceActors) = (new Circle { Name = "社团甲" }, [Person("作者甲", CreatorType.VoiceActor)]);
        await SaveAsync(audio);
        var database = Root.GetRequiredService<ScopedOperation<MediaDbContext>>();
        var circle = await database.RunAsync(db => db.Circles.Select(c => c.Id).SingleAsync());

        await People.RunAsync(s => s.DeleteCircleAsync(circle));
        await People.RunAsync(async s => await s.DeleteCreatorAsync(await IdOf("作者甲")));
        await database.RunAsync(async db =>
        {
            Assert.False(await db.Circles.AnyAsync());
            Assert.False(await db.Creators.AnyAsync());
            var left = await db.Medias.Include(m => m.Circle).Include(m => m.Creators).OrderBy(m => m.Title).ToListAsync();
            Assert.Equal([("小说", true, 0), ("音声", true, 0)], left.Select(m => (m.Title, m.Circle == null, m.Creators.Count)));
        });
    }
}
