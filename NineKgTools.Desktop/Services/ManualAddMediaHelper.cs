using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.Services;

public sealed class ManualAddMediaHelper(ScopedOperation<FilesService> filesService,
    DesktopMediaWriter writer, NavigationService navigationService)
{
    public async Task<int?> OpenByPathAsync(string path, int? expectedUnidentifiedId = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        ManualAddTarget target;
        try
        {
            target = await filesService.RunAsync(service => service.BeginManualAddAsync(path, expectedUnidentifiedId));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "手动添加媒体前的路径检测失败: {Path}", path);
            await NineKgConfirmDialog.ShowAsync(null, "无法添加媒体",
                ex is MediaConflictException ? ex.Message : "检测路径状态失败，请稍后重试。",
                confirmText: "知道了", cancelText: "");
            return null;
        }

        var id = target.ExistingMediaId ?? (await ManualAddMediaDialog.ShowAsync(target, writer))?.MediaId;
        if (id == null) return null;
        await navigationService.NavigateToAsync<MediaDetailViewModel>(vm =>
        {
            vm.Mode = MediaDetailMode.EmbeddedPage;
            vm.RequestOpenDetail(id.Value);
        });
        return id;
    }
}
