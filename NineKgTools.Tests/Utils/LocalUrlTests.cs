using NineKgTools.Utils;

namespace NineKgTools.Tests.Utils;

public class LocalUrlTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/media/12")]
    [InlineData("/search?q=a&types=Media")]
    [InlineData("/hangfire")]
    public void SitePaths_AreAccepted(string url) => Assert.True(LocalUrl.IsLocal(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("media/12")]
    [InlineData("https://evil.example/")]
    [InlineData("//evil.example/")]
    [InlineData("/\\evil.example/")]
    [InlineData("/\t/evil.example/")]
    [InlineData("/\n/evil.example/")]
    [InlineData("/path\\..\\evil")]
    public void AnythingABrowserCouldTakeOffSite_IsRejected(string? url) => Assert.False(LocalUrl.IsLocal(url));
}
