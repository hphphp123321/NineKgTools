using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Websites.Bangumi.Model;

namespace NineKgTools.Core.Services.Websites.Bangumi;

/// <summary>关系来自作品名单，人物详情只补充名称、简介和头像。同一人物可以在同一作品中有多个职责。</summary>
internal sealed class BangumiCredits
{
    private readonly Dictionary<CreatorType, List<WorkCreator>> _people = [];
    public WorkCircle? Circle { get; private set; }
    public List<WorkCircle> Makers { get; } = [];

    public ImmutableArray<WorkCreator> For(CreatorType role) =>
        _people.TryGetValue(role, out var list) ? [.. list] : [];

    public static async Task<BangumiCredits> LoadAsync(BangumiApi api, int subjectId, TopCategory category,
        CancellationToken ct)
    {
        var credits = new BangumiCredits();
        var profiles = new Dictionary<int, PersonDetail>();
        var roles = new HashSet<(int Id, CreatorType Role)>();
        var makers = new HashSet<int>();

        async Task<PersonDetail> Profile(int id)
        {
            if (!profiles.TryGetValue(id, out var detail))
                profiles[id] = detail = await api.PersonAsync(id, ct);
            return detail;
        }

        async Task AddPerson(int id, CreatorType role, string? stageName = null)
        {
            if (id <= 0 || !roles.Add((id, role))) return;
            var detail = await Profile(id);
            var name = string.IsNullOrWhiteSpace(stageName) ? detail.Name : stageName;
            if (!credits._people.TryGetValue(role, out var list)) credits._people[role] = list = [];
            list.Add(new WorkCreator(name, [role], [], detail.Images.ToWorkImage(), detail.Summary, null));
        }

        foreach (var person in await api.PeopleAsync(subjectId, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (person.Id <= 0) continue;
            var circle = (category, person.Relation) is
                (TopCategory.Video, "企画") or (TopCategory.Game, "开发") or
                (TopCategory.Text or TopCategory.Picture, "出版社");
            var maker = category == TopCategory.Video && person.Relation is "制作" or "动画制作";
            if (circle || maker)
            {
                var detail = await Profile(person.Id);
                var company = new WorkCircle(detail.Name, [], detail.Images.ToWorkImage(), detail.Summary, null);
                if (circle) credits.Circle = company;
                else if (makers.Add(person.Id)) credits.Makers.Add(company);
                continue;
            }

            if (ModelConversionExtension.CreatorRole(person.Relation) is { } role && Supports(category, role))
                await AddPerson(person.Id, role);
        }

        if (category is TopCategory.Video or TopCategory.Game)
        {
            foreach (var character in await api.CharactersAsync(subjectId, ct))
            foreach (var actor in character.Actors ?? [])
            {
                ct.ThrowIfCancellationRequested();
                await AddPerson(actor.Id, CreatorType.VoiceActor, actor.Name);
            }
        }
        return credits;
    }

    private static bool Supports(TopCategory category, CreatorType role) => role switch
    {
        CreatorType.Director => category == TopCategory.Video,
        CreatorType.ScreenWriter or CreatorType.Musician or CreatorType.VoiceActor =>
            category is TopCategory.Game or TopCategory.Video,
        CreatorType.Author => category is TopCategory.Text or TopCategory.Picture or TopCategory.Game,
        CreatorType.Illustrator => true,
        _ => false
    };
}
