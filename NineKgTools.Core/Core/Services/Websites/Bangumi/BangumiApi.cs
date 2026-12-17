using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Websites.Bangumi.Model;

namespace NineKgTools.Core.Services.Websites.Bangumi;

/// <summary>一次识别中的搜索、条目和人员查询共用同一份凭证。</summary>
internal sealed class BangumiApi(HttpService http, string apiKey)
{
    private readonly AuthenticationHeaderValue? _authorization =
        string.IsNullOrWhiteSpace(apiKey) ? null : new("Bearer", apiKey.Trim());

    private async Task<T> ReadAsync<T>(string path, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        var response = await http.Get($"https://api.bgm.tv/{path}", authorization: _authorization, cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(response)) throw new InvalidDataException("Bangumi 返回空响应");
        return JsonSerializer.Deserialize<T>(response) ?? throw new JsonException("Bangumi 返回空数据");
    }

    public async Task<BangumiSearchResult> SearchAsync(string keyword, CancellationToken ct)
    {
        var result = await ReadAsync<BangumiSearchResult>($"search/subject/{Uri.EscapeDataString(keyword)}", ct);
        if (result.List == null && result.Results != 0)
            throw new JsonException("Bangumi 搜索响应缺少条目列表");
        return result;
    }

    public async Task<SubjectInfo?> SubjectAsync(int id, CancellationToken ct)
    {
        SubjectInfo subject;
        try
        {
            subject = await ReadAsync<SubjectInfo>($"v0/subjects/{id}", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (subject.Id != id || subject.Type == 0 || string.IsNullOrWhiteSpace(subject.Name))
            throw new JsonException($"Bangumi 条目 {id} 的编号不符或缺少名称、类型");
        return subject;
    }

    public Task<List<PersonInfo>> PeopleAsync(int id, CancellationToken ct) =>
        ReadAsync<List<PersonInfo>>($"v0/subjects/{id}/persons", ct);

    public Task<List<CharacterInfo>> CharactersAsync(int id, CancellationToken ct) =>
        ReadAsync<List<CharacterInfo>>($"v0/subjects/{id}/characters", ct);

    public async Task<PersonDetail> PersonAsync(int id, CancellationToken ct)
    {
        var person = await ReadAsync<PersonDetail>($"v0/persons/{id}", ct);
        if (person.Id != id || string.IsNullOrWhiteSpace(person.Name))
            throw new JsonException($"Bangumi 人物 {id} 的编号不符或缺少名称");
        return person;
    }
}
