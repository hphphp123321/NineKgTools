using System.Net;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.HostFiles;

internal static class FileExplorerRegistration
{
    public static void AddFileExplorer(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<IFileExplorerService>(provider =>
        {
            var request = provider.GetRequiredService<IHttpContextAccessor>().HttpContext;
            IFileExplorerService? local = !IsDirectLocalRequest(request) ? null
                : OperatingSystem.IsWindows() ? new WindowsFileExplorerService()
                : OperatingSystem.IsMacOS() ? new MacFileExplorerService()
                : OperatingSystem.IsLinux() ? new LinuxFileExplorerService() : null;
            return local == null ? new RemoteFileExplorerService() : new TimedFileExplorerService(local, provider.GetRequiredService<StorageProbe>());
        });
    }

    // Blazor 作用域未必有请求上下文。无法确认是本机直连时禁止启动宿主进程。
    private static bool IsDirectLocalRequest(HttpContext? context)
    {
        if (context?.Connection.RemoteIpAddress is not { } remote) return false;
        var headers = context.Request.Headers;
        if (headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Forwarded-For") ||
            headers.ContainsKey("X-Real-IP")) return false;

        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        return IPAddress.IsLoopback(remote) || remote.Equals(context.Connection.LocalIpAddress);
    }
}
