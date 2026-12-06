// scRGB の経路には線形 scRGB の色タグと FP16、モニター ICC の経路には sRGB の色タグと BGRA8 を指定する。
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery
{
    internal static class NativePreviewFormat
    {
        internal static PixelFormat NativePixelFormat(this PreviewDisplayRouteDecision decision) =>
            decision.RequiresScRgb ? PixelFormat.Rgba16Float : PixelFormat.Bgra8Unorm;

        internal static PreviewTargetColorSpace NativeColorSpace(this PreviewDisplayRouteDecision decision) =>
            decision.RequiresScRgb ? PreviewTargetColorSpace.ScRgbLinear : PreviewTargetColorSpace.Srgb;
    }
}
