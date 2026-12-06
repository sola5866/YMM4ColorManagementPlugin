using System.Windows;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.ColorManagement.Adapter
{
    internal sealed class FFmpegVideoFileWriterAdapter : IColorManagedVideoFileWriterAdapter<FFmpegVideoFileWriterPlugin>
    {
        public string Name => "FFmpeg Writer";
        public bool UseHostProgress => false;

        public IVideoFileWriter CreateVideoFileWriter(FFmpegVideoFileWriterPlugin plugin, string path, VideoInfo info)
        {
            FFmpegWriterReceiver? receiver = null;
            var session = (FfmpegWriterSession)plugin.CreateProjectOutputVideoFileWriter(path, info,
                device => receiver!.GetTransformInput(device));
            return receiver = new FFmpegWriterReceiver(session);
        }

        public UIElement? GetVideoConfigView(FFmpegVideoFileWriterPlugin plugin, string projectName, VideoInfo info,
            int length, VideoFileWriterSettingsContext context)
            => plugin.GetColorManagedConfigView(projectName, info, length, () =>
            {
                var output = context.GetProjectColor().OutputColor;
                return (output.ColorSpaceId, output.ReferenceWhiteNits, output.PeakLuminanceNits);
            });
    }
}
