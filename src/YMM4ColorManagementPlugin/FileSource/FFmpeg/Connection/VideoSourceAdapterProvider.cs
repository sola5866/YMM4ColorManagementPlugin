using YMM4ColorManagementPlugin.Packaging;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Connection
{
    internal static class VideoSourceAdapterProvider
    {
        private static readonly EmbeddedAdapterLoader Loader =
            new(typeof(VideoSourceAdapterProvider).Assembly, "YMM4ColorManagementPlugin.FFmpeg.EmbeddedAdapter.dll");

        public static IPlugin? Create(Type target, Type contract)
        {
            if (target != typeof(FFmpegVideoFileSourcePlugin) || !contract.IsGenericType)
            {
                return null;
            }

            return contract.GetGenericTypeDefinition().FullName switch
            {
                "YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedVideoFileRgbAdapter`1"
                    => Loader.Create("YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.FileRgb.FFmpegFileRgbAdapter"),
                "YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedVideoFileSourceAdapter`1"
                    => Loader.Create("YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.VideoInput.FfmpegVideoSourceAdapter"),
                _ => null
            };
        }
    }
}
