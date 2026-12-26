using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class ManualAddTests : LibraryFixture
{
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<FilesService> Files => Use<FilesService>();
    private Task<ManualAddTarget> BeginAsync(string path, int? id = null) =>
        Files.RunAsync(s => s.BeginManualAddAsync(path, id));

    [Theory]
    [InlineData(TopCategory.Audio, typeof(AudioMedia))]
    [InlineData(TopCategory.Video, typeof(VideoMedia))]
    [InlineData(TopCategory.Picture, typeof(PictureMedia))]
    [InlineData(TopCategory.Game, typeof(GameMedia))]
    [InlineData(TopCategory.Text, typeof(TextMedia))]
    public async Task Form_CreatesTypedMediaAndKeepsItsOriginalPath(TopCategory category, Type expected)
    {
        var path = Source("file.mp3").FullPath;
        var target = await BeginAsync(path);
        Assert.False(target.ReplacesPending);
        Assert.Null(target.ExistingMediaId);
        target.Source.FullPath = "other";
        var draft = target.CreateDraft("  Manual  ", category, summary: " Notes ", rating: 4);
        draft.Preview.Source = Source("swap.mp3");
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));
        var id = await Files.RunAsync(s => s.CommitAsync(draft));
        Assert.Equal(id, await Files.RunAsync(s => s.CommitAsync(draft)));
        var saved = await Database.RunAsync(db => db.Medias.Include(m => m.Category).Include(m => m.Source).SingleAsync());
        Assert.IsType(expected, saved);
        Assert.Equal(id, saved.Id);
        Assert.Equal(category, saved.Category.TopCategory);
        Assert.Equal("Manual", saved.Title);
        Assert.Equal("Notes", saved.Summary);
        Assert.Equal(4, saved.Rating);
        Assert.Equal(path, saved.Source!.FullPath);
        var existing = await BeginAsync(path);
        Assert.Equal(id, existing.ExistingMediaId);
        Assert.Throws<MediaConflictException>(() => existing.CreateDraft("Again", category));
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task InvalidInputsAndCancellation_DoNotCreateASource()
    {
        var path = Source("album.mp3").FullPath;
        var target = await BeginAsync(path);
        Assert.Throws<MediaConflictException>(() => target.CreateDraft(" ", TopCategory.Audio));
        Assert.Throws<MediaConflictException>(() => target.CreateDraft("Name", TopCategory.Unknown));
        Assert.Throws<MediaConflictException>(() => target.CreateDraft("Name", TopCategory.Audio, StaticCategories.OtherGame));
        Assert.Throws<MediaConflictException>(() => target.CreateDraft("Name", TopCategory.Audio, rating: 6));
        var chosen = StaticCategories.CategoryList.First(c => c.TopCategory == TopCategory.Audio &&
            c.Id != StaticCategories.OtherAudio.Id);
        var draft = target.CreateDraft("Album", TopCategory.Audio, chosen);
        Assert.Equal(chosen.Id, draft.Preview.Category.Id);
        Assert.NotSame(chosen, draft.Preview.Category);
        Assert.Equal("暂无简介", draft.Preview.Summary);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Files.RunAsync(s => s.CommitAsync(draft, new CancellationToken(true))));
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));
    }

    [Fact]
    public async Task ConcurrentForms_CannotRenameTheWinnerOrConsumeALaterCandidate()
    {
        var path = Source("album.mp3").FullPath;
        var stale = await BeginAsync(path);
        var second = await BeginAsync(path);
        var saved = second.CreateDraft("First", TopCategory.Audio);
        await Files.RunAsync(s => s.CommitAsync(saved));
        await Assert.ThrowsAsync<MediaConflictException>(() =>
            Files.RunAsync(s => s.CommitAsync(stale.CreateDraft("Second", TopCategory.Audio))));
        Assert.Equal("First", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));

        var late = Audio("later.mp3", "Later");
        var early = await BeginAsync(late.Source!.FullPath);
        await Files.RunAsync(s => s.SavePendingAsync(new MediaDraft(late)));
        await Assert.ThrowsAsync<MediaConflictException>(() =>
            Files.RunAsync(s => s.CommitAsync(early.CreateDraft("Early", TopCategory.Audio))));
        var target = await BeginAsync(late.Source.FullPath);
        Assert.True(target.ReplacesPending);
        var pending = Use<PendingIdentificationService>();
        var replacement = (await pending.RunAsync(s => s.LoadDraftAsync(late.Source.Id)))!;
        replacement.Preview.Title = "Replacement";
        await Files.RunAsync(s => s.SavePendingAsync(replacement));
        await Assert.ThrowsAsync<MediaConflictException>(() =>
            Files.RunAsync(s => s.CommitAsync(target.CreateDraft("Late", TopCategory.Audio))));
        await Assert.ThrowsAsync<MediaConflictException>(() =>
            Files.RunAsync(s => s.SavePendingAsync(new MediaDraft(Audio("later.mp3", "Unversioned")))));
        var current = Assert.Single(await pending.RunAsync(s => s.GetDraftsAsync()));
        Assert.Equal("Replacement", current.Preview.Title);
        var confirmed = await BeginAsync(late.Source.FullPath);
        Assert.True(confirmed.ReplacesPending);
        await Files.RunAsync(s => s.CommitAsync(confirmed.CreateDraft("Chosen", TopCategory.Audio)));
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
        Assert.Equal(2, await Database.RunAsync(db => db.Medias.CountAsync()));
    }

    [Theory]
    [InlineData("untouched", false)]
    [InlineData("untouched", true)]
    [InlineData("cover added", true)]
    [InlineData("replaced", false)]
    [InlineData("replaced", true)] // 文件夹没有换，里面的音轨全换了
    [InlineData("restored", false)] // 看到说明之后，把原来的放了回来
    [InlineData("restored", true)]
    [InlineData("replaced again", false)] // 看到说明之后又换了一个
    [InlineData("replaced again", true)]
    public async Task FileReplacedWhileTheFormIsOpen_IsCheckedByTheUserFirst(string what, bool folder)
    {
        // 资料是对着打开表单时的那个文件填的，不能和之后换上来的拼在一起
        var path = Path.Combine(Folder, folder ? "专辑" : "作品.mp3");
        string At(string content) => folder ? Path.Combine(Directory.CreateDirectory(path).FullName, $"{content}.mp3") : path;
        async Task PutAsync(string content, string? instead = null)
        {
            if (instead != null) File.Move(At(instead), Path.Combine(Folder, $"移走的 {instead}.mp3")); // 不删掉，编号才不会马上又给别的文件用
            await File.WriteAllTextAsync(At(content), new string('歌', content[0] - 'A' + 1));
        }
        await PutAsync("A");
        var candidate = Audio("unused.mp3", "识别到的");
        candidate.Source = new MediaSource(path);
        await Files.RunAsync(s => s.SavePendingAsync(new MediaDraft(candidate)));
        var target = await BeginAsync(path);
        Assert.True(target.ReplacesPending);
        Task<int> SubmitAsync() => Files.RunAsync(s => s.CommitAsync(target.CreateDraft("自己填的", TopCategory.Audio, summary: "写了很久")));
        async Task RejectAsync(string reason)
        {
            for (var i = 0; i < 2; i++) // 说明刚出来，紧接着的一下不算看过
                Assert.Equal(reason, (await Assert.ThrowsAsync<MediaConflictException>(SubmitAsync)).Message);
            Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
            Assert.Equal("识别到的", Assert.Single(await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync())).Preview.Title);
            await Task.Delay(1100);
        }

        if (what == "cover added") await File.WriteAllTextAsync(Path.Combine(path, "cover.jpg"), "封面");
        else if (what != "untouched")
        {
            await PutAsync("B", instead: "A");
            await RejectAsync((folder ? "文件夹里的“A.mp3”在填写之后不见了" : "这个位置的文件和填写时不一样了") + "，没有入库。填写的内容都还在，请核对还是不是这部作品，是的话再提交一次。");
        }
        if (what == "restored")
        {
            File.Delete(At("B"));
            File.Move(Path.Combine(Folder, "移走的 A.mp3"), At("A"));
        }
        if (what == "replaced again")
        {
            await PutAsync("C", instead: "B");
            await RejectAsync("你核对之后，这个位置的内容又变了，没有入库。请再核对一次还是不是这部作品。");
        }
        await SubmitAsync();
        var saved = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal(("自己填的", "写了很久", path), (saved.Title, saved.Summary, saved.Source!.FullPath));
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
        Assert.Equal(new FileInfo(At(what switch { "replaced" => "B", "replaced again" => "C", _ => "A" })).Length, saved.Size);
        // 记下的标识和内容说的是同一个文件，就是入库的这一个
        Assert.Equal((FileIdentity.Read(path), true), (SeenFile.ReadIdentity(saved.Source.FileKey), SeenFile.HasSameContent(saved.Source.FileKey, path)));
    }

    [Fact]
    public async Task RemovedOrReplacedRow_CannotStartIdentificationOrManualAdd()
    {
        var audio = Audio("row.mp3", "Old");
        var source = audio.Source!;
        await Database.RunAsync(async db =>
        {
            db.MediaSources.Add(source);
            await db.SaveChangesAsync();
        });
        var open = await BeginAsync(source.FullPath, source.Id);
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        await Assert.ThrowsAsync<MediaConflictException>(() => BeginAsync(source.FullPath, source.Id));
        await Assert.ThrowsAsync<MediaConflictException>(() =>
            Files.RunAsync(s => s.CommitAsync(open.CreateDraft("Revive", TopCategory.Audio))));
        var before = await Files.RunAsync(s => s.IdentifyForPreviewAsync(source.FullPath, null, expectedSource: source));
        Assert.IsType<IdentificationOutcome.Unavailable>(before.Outcome);

        await Files.RunAsync(s => s.SavePendingAsync(new MediaDraft(Audio("row.mp3", "Pending"))));
        var draft = Assert.Single(await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync()));
        var detail = (await Use<SourceService>().RunAsync(s => s.GetDetailsAsync(draft.Source.Id)))!;
        var row = draft.Source;
        draft.Preview.Title = "New";
        await Files.RunAsync(s => s.SavePendingAsync(draft));
        foreach (var old in new[] { detail, row })
        {
            var stale = await Files.RunAsync(s => s.IdentifyForPreviewAsync(old.FullPath, null, expectedSource: old));
            Assert.IsType<IdentificationOutcome.Unavailable>(stale.Outcome);
            Assert.Null(stale.Media);
            Assert.Null(stale.Draft);
        }
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task Preview_DistinguishesReadOnlyAndRefreshAndFillsOnlyMissingFields()
    {
        var original = Audio("local.mp3", "Personal", favorite: true);
        original.Rating = 3;
        original.Summary = "Handwritten";
        await SaveAsync(original);
        var path = original.Source!.FullPath;
        var existing = await Files.RunAsync(s => s.IdentifyForPreviewAsync(path, null));
        Assert.IsType<IdentificationOutcome.Existing>(existing.Outcome);
        Assert.Null(existing.Draft);
        Assert.Equal(original.Id, existing.Media!.Id);
        Assert.Equal(0, Website.Calls);

        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("Site", query.ExternalId) with
        {
            Rating = 5, Summary = "Other", Description = "From site"
        });
        var preview = await Files.RunAsync(s => s.IdentifyForPreviewAsync(path,
            new IdentificationOptions { Strategy = IdentificationStrategy.ForceRefresh }));
        var draft = Assert.IsType<MediaDraft>(preview.Draft);
        Assert.Same(preview.Media, draft.Preview);
        Assert.Equal("Personal", preview.Media!.Title);
        Assert.Equal("Site", draft.SuggestedTitle);
        Assert.Contains("Personal", draft.RefreshNotice);
        Assert.Contains("Site", draft.RefreshNotice);
        Assert.Contains("描述", draft.RefreshNotice);
        Assert.DoesNotContain("评分", draft.RefreshNotice);
        Assert.DoesNotContain("简介", draft.RefreshNotice);
        Assert.Equal(original.Id, await Files.RunAsync(s => s.CommitAsync(draft)));
        var saved = await Database.RunAsync(db => db.Medias.SingleAsync());
        Assert.Equal("Personal", saved.Title);
        Assert.Equal("Handwritten", saved.Summary);
        Assert.Equal(3, saved.Rating);
        Assert.Equal("From site", saved.Description);
        Assert.Equal(1, Website.Calls);
    }

    [Fact]
    public async Task Refresh_PreservesFieldsClearedOrFilledDuringReview()
    {
        var original = Audio("changed.mp3", "Local");
        original.Summary = "Old";
        original.Rating = 3;
        original.AliasTitles = ["Alias"];
        await SaveAsync(original);
        var preview = await Files.RunAsync(s => s.IdentifyForPreviewAsync(original.Source!.FullPath,
            new IdentificationOptions { Strategy = IdentificationStrategy.ForceRefresh }));
        var draft = Assert.IsType<MediaDraft>(preview.Draft);
        draft.Preview.Summary = "Website";
        draft.Preview.Rating = 5;
        draft.Preview.AliasTitles = ["Website alias"];
        draft.Preview.Description = "Website description";
        draft.Preview.SummaryTranslated = "Translated";

        await Database.RunAsync(async db =>
        {
            var current = await db.Medias.SingleAsync();
            current.Summary = "";
            current.Rating = 0;
            current.AliasTitles = [];
            current.Description = "User text";
            await db.SaveChangesAsync();
        });
        await Files.RunAsync(s => s.CommitAsync(draft));
        var saved = await Database.RunAsync(db => db.Medias.SingleAsync());
        Assert.Equal("", saved.Summary);
        Assert.Equal(0, saved.Rating);
        Assert.Empty(saved.AliasTitles);
        Assert.Equal("User text", saved.Description);
        Assert.Equal("Translated", saved.SummaryTranslated);
    }

    [Fact]
    public async Task Restaging_KeepsTheLatestSourceCategoryAndEntry()
    {
        var media = Audio("source.mp3", "Candidate");
        await Files.RunAsync(s => s.SavePendingAsync(new MediaDraft(media)));
        var draft = Assert.Single(await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync()));
        var sources = Use<SourceService>();
        await sources.RunAsync(s => s.SetCategoryAsync(draft.Source, TopCategory.Game));
        await sources.RunAsync(s => s.SetEntryFileAsync(draft.Source, "custom"));
        await Files.RunAsync(s => s.SavePendingAsync(draft));
        var source = (await sources.RunAsync(s => s.GetDetailsAsync(draft.Source.Id)))!;
        Assert.Equal(TopCategory.Game, source.PossibleTopCategory);
        Assert.Equal("custom", source.EntryFilePath);
    }
}
