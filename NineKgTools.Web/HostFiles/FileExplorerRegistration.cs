using System.Net;

namespace NineKgTools.HostFiles;

internal static class FileExplorerRegistration
{
    public static void AddFileExplorer(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<IFileExplorerService>(provider =>
        {
            var request = provider.GetRequiredService<IHttpContextAccessor>().HttpContext;
            if (!IsDirectLocalRequest(request)) return new RemoteFileExplorerService();

            if (OperatingSystem.IsWindows()) return new WindowsFileExplorerService();
            if (OperatingSystem.IsMacOS()) return new MacFileExplorerService();
            if (OperatingSystem.IsLinux()) return new LinuxFileExplorerService();
            return new RemoteFileExplorerService();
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
