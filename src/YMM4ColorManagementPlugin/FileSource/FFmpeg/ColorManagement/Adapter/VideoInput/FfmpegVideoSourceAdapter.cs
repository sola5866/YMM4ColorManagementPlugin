using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.VideoInput
{
    internal sealed class FfmpegVideoSourceAdapter : IColorManagedStandardVideoFileSourceAdapter<FFmpegVideoFileSourcePlugin>
    {
        public string Name => FFmpegVideoFileSourcePlugin.DisplayName;

        public IVideoFileSource? CreateVideoFileSource(FFmpegVideoFileSourcePlugin plugin,
            IGraphicsDevicesAndContext devices, string filePath, VideoFileSourceCreationContext creation)
            => FfmpegManagedVideoSource.Open(devices, filePath, creation);

        public (IVideoFileSource Source, Task Completion)? CreateStandardVideoFileSource(FFmpegVideoFileSourcePlugin plugin,
            IGraphicsDevicesAndContext devices, string filePath, VideoFileSourceCreationContext creation)
            => FfmpegManagedVideoSource.OpenInput(devices, filePath, creation, standardOutput: true) is { } source
                ? (source, source.Completion)
                : null;
    }
}