using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    internal static class EffectGraphColorTransition
    {
        // 公開エフェクトが報告した色とピークを、後段へ渡す入力解釈に反映する。
        internal static EffectColorState Advance(EffectColorState previous, EffectColorDescription actual,
            ColorImageInfo input, ColorImageInfo output, RgbFrameColor rgb, bool sameColor)
        {
            if (sameColor && input.ToneOutputPeakNits == output.ToneOutputPeakNits && input.ReferencePeakNits == output.ReferencePeakNits)
            {
                return previous;
            }

            var white = sameColor || rgb.ColorSpace.Transfer.Kind == TransferFunctionKind.Pq
                ? previous.InputInterpretation.EffectSdrWhiteNits
                : rgb.ColorSpace.Luminance.ReferenceWhiteNits;
            var interpretation = previous.InputInterpretation.WithEffectOutputBasis(actual.Encoding, actual.Semantics, white);
            if (output.ToneOutputPeakNits is { } tonePeak)
            {
                interpretation = interpretation.MarkModified().WithoutSourcePeak().WithReferencePeak(tonePeak, ManagedInputBasisOrigin.EffectOutput);
            }
            else if (output.ReferencePeakNits is { } referencePeak)
            {
                interpretation = interpretation.WithReferencePeak(referencePeak, ManagedInputBasisOrigin.EffectOutput);
            }
            else if (input.ToneOutputPeakNits is not null || input.ReferencePeakNits is not null)
            {
                interpretation = interpretation.WithoutSourcePeak().WithReferencePeak(null, ManagedInputBasisOrigin.Unknown);
            }

            return new(actual.Encoding, previous.Content, previous.MappingHistory, previous.ContextGeneration, actual.Semantics, interpretation);
        }
    }
}
