using YMM4ColorManagementPlugin.Packaging;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Connection
{
    internal static class WriterAdapterProvider
    {
        private static readonly EmbeddedAdapterLoader Loader =
            new(typeof(WriterAdapterProvider).Assembly, "YMM4ColorManagementPlugin.Writer.EmbeddedAdapter.dll");

        public static IPlugin? Create(Type target, Type contract)
        {
            if (target != typeof(FFmpegVideoFileWriterPlugin) || !contract.IsGenericType
                || contract.GetGenericTypeDefinition().FullName != "YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedVideoFileWriterAdapter`1")
            {
                return null;
            }

            return Loader.Create("YMM4ColorManagementPlugin.FileWriter.FFmpeg.ColorManagement.Adapter.FFmpegVideoFileWriterAdapter");
        }
    }
}
