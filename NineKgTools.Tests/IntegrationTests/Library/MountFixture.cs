using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>存储断开时露出来的挂载点，之后再把存储接上。</summary>
public abstract class MountFixture(ITestOutputHelper output) : RenameFixture(patience: 30, settle: 0.4, check: 1, output)
{
    private protected string Detached => Folder + "-detached";
    private protected bool IsRecovering => Monitor.GetStatus(Folder)!.IsRecovering;

    /// <summary>存储接上了。挂载点里原来放着的被盖在下面，不会收到删除的通知。</summary>
    private protected void Attach()
    {
        if (Directory.Exists(Folder)) MoveFolder(Folder, $"{Folder}-leftovers{++_times}");
        MoveFolder(Detached, Folder);
    }

    private int _times;

    private protected async Task WatchedAgainAsync()
    {
        await UntilAsync(() => IsRecovering);
        await UntilAsync(() => !IsRecovering);
    }
}
