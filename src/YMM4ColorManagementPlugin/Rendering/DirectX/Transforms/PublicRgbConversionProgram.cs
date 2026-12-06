using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>公開変換の数値計画を、共有の GPU 符号化と互換トーンに結び付けます。</summary>
    internal static class PublicRgbConversionProgram
    {
        internal static GpuEncodingProgram Create(RgbConversionPreparation preparation, ColorConversionPlan request,
            AlphaMode inputAlpha = AlphaMode.Premultiplied)
        {
            var lut = preparation.CompatibilityTone switch
            {
                ToneMappingKind.Ymm4Hlg => Ymm4CompatibilityToneLuts.Create("Ymm4Hlg", preparation.CompatibilityWhiteNits!.Value),
                ToneMappingKind.Ymm4Pq => Ymm4CompatibilityToneLuts.Create("Ymm4Pq", preparation.CompatibilityWhiteNits!.Value),
                _ => null,
            };
            var targetWhite = request.Target.Luminance.ReferenceWhiteNits ?? 1;
            var output = new PixelEncoding(ColorPrimaries.DefinitionBased, ColorTransfer.DefinitionBased,
                ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, targetWhite, preparation.ToneOutputPeakNits is > 0
                    ? preparation.ToneOutputPeakNits.Value : targetWhite, request.Target.Luminance.LinearUnitNits,
                AlphaMode.Premultiplied, true, true, false);
            var program = GpuEncodingProgram.GenerateRgbConversion(preparation.Input, preparation.Output, output)
                ?? throw new NotSupportedException("公開 RGB 変換のシェーダーを構成できません。");
            var mapping = RgbMappingShaderSource.CreateForPublicConversion(preparation, lut);
            return (mapping is null ? program : program.WithLinearMapping(mapping, lut?.Data))
                .WithPublicPixels(inputAlpha, request.AlphaMode, request.PixelFormat);
        }
    }
}
