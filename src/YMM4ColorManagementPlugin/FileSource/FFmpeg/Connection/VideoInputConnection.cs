// ホストが準備中または接続を拒否した場合は、標準経路に切り替えず理由を呼び出し側へ返す。
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Connection
{
    internal static class VideoInputConnection
    {
        private static readonly OptionalColorManagementFeature<
            Func<IVideoFileSourcePlugin, IGraphicsDevicesAndContext, string, (bool Accepted, IVideoFileSource? Source)>> connection =
            new("video-input", 1, "ymm4");

        internal static void Prepare() => connection.Prepare();

        internal static IVideoFileSource? Create(FFmpegVideoFileSourcePlugin plugin, IGraphicsDevicesAndContext devices, string path)
        {
            var feature = connection.Current;
            if (feature.Status is "pending" or "blocked")
            {
                throw new InvalidOperationException(feature.Reason ?? "Color management video input is not available yet.");
            }

            if (feature.Endpoint is { } connect)
            {
                var result = connect(plugin, devices, path);
                if (result.Accepted)
                {
                    return result.Source;
                }
            }

            return Opening.FfmpegVideoInputFactory.CreateStandard(devices, path);
        }
    }
}
