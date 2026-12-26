using System.Runtime.CompilerServices;

namespace NineKgTools.Web.Tests;

/// <summary>等页面刷新的测试会占着线程。机器核数少的时候线程不够用，线程池补得又慢，还没轮到检查就超时了。</summary>
internal static class ThreadPoolSetup
{
    [ModuleInitializer]
    internal static void AddThreads()
    {
        ThreadPool.GetMinThreads(out var workers, out var io);
        ThreadPool.SetMinThreads(Math.Max(workers, 32), io);
    }
}
