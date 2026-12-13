using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>公開変換の数値計画を、共有の GPU 符号化と互換トーンに結び付けます。</summary>
    internal static class PublicRgbConversionProgram
    {
        internal static GpuEncodingProgram CreateNumeric(RgbConversionPreparation preparation, ColorSpace target)
        {
            var targetWhite = target.Luminance.ReferenceWhiteNits ?? 1;
            var output = new PixelEncoding(ColorPrimaries.DefinitionBased, ColorTransfer.DefinitionBased,
                ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, targetWhite, preparation.ToneOutputPeakNits is > 0
                    ? preparation.ToneOutputPeakNits.Value : targetWhite, target.Luminance.LinearUnitNits,
                AlphaMode.Premultiplied, true, true, false);
            return GpuEncodingProgram.GenerateRgbConversion(preparation.Input, preparation.Output, output)
                ?? throw new NotSupportedException("公開 RGB 変換のシェーダーを構成できません。");
        }
    }
}
