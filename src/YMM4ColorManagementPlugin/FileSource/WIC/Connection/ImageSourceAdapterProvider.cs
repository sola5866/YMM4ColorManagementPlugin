using YMM4ColorManagementPlugin.Packaging;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Connection
{
    internal static class ImageSourceAdapterProvider
    {
        private static readonly EmbeddedAdapterLoader Loader =
            new(typeof(ImageSourceAdapterProvider).Assembly, "YMM4ColorManagementPlugin.Wic.EmbeddedAdapter.dll");

        public static IPlugin? Create(Type target, Type contract)
        {
            if (target != typeof(WICImageFileSourcePlugin) || !contract.IsGenericType
                || contract.GetGenericTypeDefinition().FullName != "YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedOriginalImageFileSourceAdapter`1")
            {
                return null;
            }

            return Loader.Create("YMM4ColorManagementPlugin.FileSource.WIC.ColorManagement.Adapter.WicOriginalImageSourceAdapter");
        }
    }
}
