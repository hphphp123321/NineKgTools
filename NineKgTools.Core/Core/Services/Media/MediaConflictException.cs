namespace NineKgTools.Core.Services.Media;

/// <summary>需要用户决定的媒体冲突。消息可直接展示，重复提交无法解决冲突。</summary>
public sealed class MediaConflictException(string message) : InvalidOperationException(message);
