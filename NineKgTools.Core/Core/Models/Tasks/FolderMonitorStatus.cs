namespace NineKgTools.Core.Models.Tasks;

/// <summary>一条已注册监控的即时状态。恢复期间仍可停止，且同一路径不能重复注册。</summary>
public sealed record FolderMonitorStatus(
    string TaskId, string FolderPath, DateTime StartTime, int ProcessedCount, int FailedCount,
    DateTime? LastActivityTime, bool IsRecovering)
{
    /// <summary>上次没能开始监听时，系统给出的原因。正在监听时为空。</summary>
    public string? Problem { get; init; }
}
