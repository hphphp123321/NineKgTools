using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;

namespace NineKgTools.Tests.IntegrationTests.Library;

internal sealed class WebsiteResponses : HttpMessageHandler
{
    public List<Uri> Requests { get; } = [];
    public List<string?> Authorization { get; } = [];
    public required Func<Uri, CancellationToken, Task<string>> Reply { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Requests.Add(uri);
        Authorization.Add(request.Headers.Authorization?.ToString());
        return new HttpResponseMessage { Content = new StringContent(await Reply(uri, ct)) };
    }
}

internal sealed class OfflineWebsiteHttp(Config config, WebsiteResponses responses) : HttpService(config), IDisposable
{
    private readonly HttpClient _client = new(responses);
    public override HttpClient GetDefaultHttpClient() => _client;
    public void Dispose() => _client.Dispose();
}
