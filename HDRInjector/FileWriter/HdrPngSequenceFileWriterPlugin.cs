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
/// 16bit BT.2020 HDR 連番 PNG + WAV 書き出しプラグイン。
/// </summary>
public sealed class HdrPngSequenceFileWriterPlugin : IVideoFileWriterPlugin, IPlugin
{
    public string Name => "HDR 連番PNG + WAV 出力 (16bit BT.2020 PQ/HLG)";

    public VideoFileWriterOutputPath OutputPathMode => VideoFileWriterOutputPath.Directory;

    public string GetFileExtention() => ".png";

    public bool NeedDownloadResources() => false;

    public Task DownloadResources(ProgressMessage progress, CancellationToken token) => Task.CompletedTask;

    public IVideoFileWriter CreateVideoFileWriter(string path, VideoInfo videoInfo)
    {
        HdrExportRenderTargetPatch.BeginExport();
        try
        {
            return new HdrPngSequenceFileWriter(path, videoInfo, HdrPngSequenceWriterSettings.Current);
        }
        catch
        {
            HdrExportRenderTargetPatch.EndExport();
            throw;
        }
    }

    public UIElement GetVideoConfigView(string projectName, VideoInfo videoInfo, int length)
    {
        return HdrPngSequenceWriterSettings.CreateView();
    }
}
