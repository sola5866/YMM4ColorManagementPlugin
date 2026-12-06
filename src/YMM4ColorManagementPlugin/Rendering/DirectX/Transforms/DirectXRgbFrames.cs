using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>汎用 RGB 要求を発行したコールバック中に、ネイティブ参照を借用する入口です。</summary>
    internal static class DirectXRgbFrames
    {
        public static void BorrowImage(ICompositeFrameReadScope scope, IColorFrame frame, ID2D1DeviceContext context, Action<ID2D1Image> draw)
        {
            ArgumentNullException.ThrowIfNull(draw);
            DirectXPreviewFrameAccess.BorrowRgb(scope, frame, context, draw);
        }
    }
}
