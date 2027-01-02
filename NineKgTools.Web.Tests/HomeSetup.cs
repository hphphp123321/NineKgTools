using System.Runtime.CompilerServices;

namespace NineKgTools.Web.Tests;

/// <summary>
/// 媒体源页和选择框默认打开用户的主目录。里面有多少东西每台机器不一样，多的话慢的机器要渲染十几秒，这期间别的检查都轮不到，所以换成空的。
/// Windows 上主目录在哪里不看这个变量，照旧。
/// </summary>
internal static class HomeSetup
{
    [ModuleInitializer]
    internal static void UseEmptyHome()
    {
        var home = Directory.CreateTempSubdirectory("ninekg-home-");
        Environment.SetEnvironmentVariable("HOME", home.FullName);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => home.Delete(recursive: true);
    }
}
