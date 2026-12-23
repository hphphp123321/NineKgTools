using NineKgTools.Core.Services.Files;

namespace NineKgTools.HostFiles;

/// <summary>
/// 打开之前先限时确认存储有答复。断开的网络盘可能一直不返回：点了没有反应，恢复之后程序又自己启动起来，点过几次就启动几次。
/// </summary>
internal sealed class TimedFileExplorerService(IFileExplorerService inner, StorageProbe storage) : IFileExplorerService
{
    public bool IsLocalAccessSupported => inner.IsLocalAccessSupported;

    public Task<FileOperationResult> ShowFileInExplorerAsync(string filePath) =>
        OpenAsync(filePath, () => inner.ShowFileInExplorerAsync(filePath));

    public Task<FileOperationResult> OpenFolderInExplorerAsync(string folderPath) =>
        OpenAsync(folderPath, () => inner.OpenFolderInExplorerAsync(folderPath));

    public Task<FileOperationResult> OpenFileWithDefaultAppAsync(string filePath) =>
        OpenAsync(filePath, () => inner.OpenFileWithDefaultAppAsync(filePath));

    public Task<FileOperationResult> RunExecutableAsync(string executablePath, string? arguments = null) =>
        OpenAsync(executablePath, () => inner.RunExecutableAsync(executablePath, arguments));

    private async Task<FileOperationResult> OpenAsync(string path, Func<Task<FileOperationResult>> open)
    {
        var (answered, _) = await storage.ReadAsync(path, () => Path.Exists(path), patient: true); // 在不在由后面打开时说明
        return answered ? await open() : FileOperationResult.Fail($"没有打开：{StorageProbe.NoAnswer}。", FileOperationError.FileNotFound);
    }
}
