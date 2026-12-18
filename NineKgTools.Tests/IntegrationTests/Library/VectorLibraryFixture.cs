using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NineKgTools.Core.Services.Configs;
using System.Net;
using System.Text.Json;

namespace NineKgTools.Tests.IntegrationTests.Library;

public abstract class VectorLibraryFixture : LibraryFixture
{
    private int _requests;

    protected int Requests => Volatile.Read(ref _requests);

    // 只替换网络端点。嵌入服务、缓存和 sqlite-vec 的读写均走生产路径。
    protected async Task<WebApplication> StartAsync(Func<string, HttpContext, Task<float[]>> respond)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapPost("/v1/embeddings", async (JsonElement body, HttpContext context) =>
        {
            Interlocked.Increment(ref _requests);
            var input = body.GetProperty("input");
            var text = input.ValueKind == JsonValueKind.Array ? input.EnumerateArray().Single().GetString() : input.GetString();
            var values = await respond(text!, context);
            return Results.Json(new { data = new[] { new { index = 0, embedding = values } } });
        });
        await app.StartAsync();
        var ai = Root.GetRequiredService<Config>().Ai;
        ai.UseAi = true;
        ai.OpenAi.ApiKey = "local-test";
        ai.OpenAi.BaseDomain = app.Urls.Single();
        ai.Vector.Db.ConnectionString = $"Data Source={Path.Combine(Folder, "vectors.db")};Pooling=False";
        return app;
    }

    protected static float[] Valid(int axis = 0)
    {
        var values = new float[1536];
        values[axis] = 1;
        return values;
    }
}
