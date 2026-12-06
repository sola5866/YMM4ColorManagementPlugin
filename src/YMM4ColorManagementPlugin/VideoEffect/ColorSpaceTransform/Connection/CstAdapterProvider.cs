using YMM4ColorManagementPlugin.Packaging;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Connection
{
    internal static class CstAdapterProvider
    {
        private static readonly EmbeddedAdapterLoader Loader =
            new(typeof(CstAdapterProvider).Assembly, "YMM4ColorManagementPlugin.Cst.EmbeddedAdapter.dll");

        public static IPlugin? Create(Type target, Type contract)
        {
            if (!contract.IsGenericType || contract.GenericTypeArguments[0] != target
                || contract.GetGenericTypeDefinition().FullName != "YMM4ColorManagementPlugin.Rendering.DirectX.Adapters.IColorManagedVideoEffectAdapter`1")
            {
                return null;
            }

            var adapterName = target == typeof(ColorSpaceTransformVideoEffect) ? "ColorSpaceTransformAdapter"
                : target == typeof(ToneMappingVideoEffect) ? "ToneMappingAdapter"
                : target == typeof(GamutMappingVideoEffect) ? "GamutMappingAdapter"
                : null;
            return adapterName is null ? null
                : Loader.Create("YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter." + adapterName);
        }
    }
}
