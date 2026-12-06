using YMM4ColorManagementPlugin.FileSource.FFmpeg;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.FileRgb
{
    /// <summary>YMM4が選んだFFmpeg素材ソースから、更新時刻に対応する色記述付きRGBを借ります。</summary>
    internal sealed class FFmpegFileRgbAdapter : IColorManagedVideoFileRgbAdapter<FFmpegVideoFileSourcePlugin>
    {
        public string Name => "FFmpeg File RGB";

        public IColorManagedVideoFileRgbPublisher? AttachRgbRead(FFmpegVideoFileSourcePlugin plugin,
            IVideoFileSource source, IGraphicsDevicesAndContext devices)
            => FileRgbPublisher.TryAttach(source, devices.DeviceContext);
    }
}
