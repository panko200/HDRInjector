using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using HDRInjector.Patches;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace HDRInjector.FileWriter;

/// <summary>
/// HDRタイムラインを自然なHDR→SDRトーンマップで標準Rec.709 MP4として書き出すプラグイン。
/// </summary>
public sealed class SdrToneMappedVideoFileWriterPlugin : IVideoFileWriterPlugin, IPlugin
{
    public string Name => "SDR 動画出力 (HDR→SDR トーンマップ / MP4 H.264)";

    public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.File;

    public string GetFileExtention() => ".mp4";

    public bool NeedDownloadResources() => false;

    public Task DownloadResources(ProgressMessage progress, CancellationToken token) => Task.CompletedTask;

    public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
    {
        HdrExportRenderTargetPatch.BeginExport();
        try
        {
            return new SdrToneMappedVideoFileWriter(path, videoInfo, SdrToneMappedWriterSettings.Current);
        }
        catch
        {
            HdrExportRenderTargetPatch.EndExport();
            throw;
        }
    }

    public UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
    {
        return SdrToneMappedWriterSettings.CreateView();
    }
}
