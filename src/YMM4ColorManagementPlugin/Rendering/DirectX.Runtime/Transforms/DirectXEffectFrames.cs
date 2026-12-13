using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YukkuriMovieMaker.Commons;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    internal static class DirectXEffectFrames
    {
        /// <summary>準備済みの素材符号化と乗算済みアルファから、所有権付きの FP32 画像を作ります。</summary>
        public static ID2D1Image BuildPreparedEffectGraph(IGraphicsDevicesAndContext graphics,
            IPreparedTransform preparation, ID2D1Image input)
        {
            ArgumentNullException.ThrowIfNull(graphics);
            ArgumentNullException.ThrowIfNull(preparation);
            ArgumentNullException.ThrowIfNull(input);
            return PreparedTransformBinding.UseCurrentProvider<AnalyticPreparedTransform, ID2D1Image>(preparation, analytic =>
            {
                using var transform = new ColorSpaceTransformShader(graphics);
                transform.RequireFloat32(graphics);
                transform.Configure(analytic.Parameters);
                transform.SetInput(0, input, true);
                transform.SetInput(1, input, true);
                return transform.Output;
            });
        }
    }
}
