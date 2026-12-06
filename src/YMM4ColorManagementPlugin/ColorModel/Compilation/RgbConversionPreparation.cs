using System.Security.Cryptography;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>RGB 変換を、実行先に依存しない符号化・原色・マッピングの数値計画にします。</summary>
    internal sealed record RgbConversionPreparation(ColorEncodingPlan Input, ColorEncodingPlan Output,
        MobiusToneMappingPlan? Tone, GamutMappingPlan? Gamut, ToneMappingKind CompatibilityTone,
        double? CompatibilityWhiteNits, double? ToneOutputPeakNits, bool GamutMapsToBlack)
    {
        internal static ColorResult<RgbConversionPreparation> TryCreate(ColorSpace? input, ColorConversionPlan conversion,
            ColorConversionConditions conditions)
        {
            ArgumentNullException.ThrowIfNull(conversion);
            input = conversion.InterpretInputAs ?? input;
            if (input is null)
            {
                return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.UnknownColor);
            }

            var target = conversion.Target;
            var tone = conversion.Mapping.Tone;
            bool compatibilityTone = tone.Kind is ToneMappingKind.Ymm4Hlg or ToneMappingKind.Ymm4Pq;
            bool inputRelative = input.Luminance.LinearUnitNits is null;
            bool outputRelative = target.Luminance.LinearUnitNits is null;
            bool gamutUsesPeak = conversion.Mapping.Gamut.Kind != GamutMappingKind.None && conditions.GamutPeakNits is not null;
            bool needsAbsolute = inputRelative != outputRelative || tone.Kind != ToneMappingKind.None || gamutUsesPeak;
            if (conditions.SdrWhiteNits is null && (compatibilityTone || needsAbsolute && (inputRelative || outputRelative)))
            {
                return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.MissingConditions);
            }

            try
            {
                // 相対同士では便宜上同じ線形単位に置きます。フレームに付ける色定義は相対白のままです。
                double relativeWhite = conditions.SdrWhiteNits ?? 100;
                var before = PrepareSpace(input, input.Luminance.LinearUnitNits ?? relativeWhite);
                var after = PrepareSpace(target, target.Luminance.LinearUnitNits ?? relativeWhite);
                var preparedTone = tone.Kind switch
                {
                    ToneMappingKind.RgbClip => MobiusToneMappingPlan.CreateRgbClip(tone.OutputPeakNits!.Value),
                    ToneMappingKind.Mobius => MobiusToneMappingPlan.Create(tone.InputPeakNits!.Value,
                        tone.OutputPeakNits!.Value, tone.KneeNits!.Value, Math.Pow(2, tone.ExposureEv!.Value),
                        (100 - tone.HighlightSaturationPercent!.Value) / 100),
                    _ => null,
                };
                preparedTone?.ValidateMatrices(after.CanonicalToRgb.Values, after.RgbToCanonical.Values);
                var method = conversion.Mapping.Gamut;
                var gamutPeakNits = conditions.GamutPeakNits ?? tone.OutputPeakNits;
                var black = method.Kind != GamutMappingKind.None && gamutPeakNits is 0;
                var gamut = method.Kind == GamutMappingKind.None || black ? null :
                    GamutMappingPlan.Create(method.Kind == GamutMappingKind.RgbClip ? 1 : 2,
                        method.StartPercent ?? 0, gamutPeakNits is { } peak ? ScalarEncodingPreparation.PositiveFloat(peak / 100) : 0,
                        after.CanonicalToRgb.Values, after.RgbToCanonical.Values);
                return ColorResult<RgbConversionPreparation>.Ok(new(before, after, preparedTone, gamut,
                    compatibilityTone ? tone.Kind : ToneMappingKind.None, compatibilityTone ? conditions.SdrWhiteNits : null,
                    tone.OutputPeakNits, black));
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or FormatException or
                InvalidOperationException or NotSupportedException or OverflowException)
            {
                return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
        }

        private static ColorEncodingPlan PrepareSpace(ColorSpace space, double unitNits)
        {
            var primaries = new TransformPrimaries(Xy(space.Primaries.Red), Xy(space.Primaries.Green), Xy(space.Primaries.Blue),
                Xy(space.WhitePoint.Value));
            var matrix = RgbPrimaryMatrix.CreateRgbToXyz(ToMath(primaries.Red), ToMath(primaries.Green), ToMath(primaries.Blue),
                ToMath(primaries.White));
            var (forward, inverse) = ScalarEncodingPreparation.PrepareMatrices(primaries, matrix);
            var transfer = RgbTransferPreparation.Create(space.Transfer);
            // 共有の PQ の式は絶対 nit を返し、HLG は OOTF が 100 nit 単位への変換を担当します。
            double scale = space.Transfer.Kind switch
            {
                TransferFunctionKind.Pq => .01,
                TransferFunctionKind.Hlg => 1,
                _ => unitNits / 100,
            };
            var identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { space, unitNits })));
            var reference = new EncodingReference(DefinitionScope.Item, "sdk8-rgb", identity);
            return new(reference, new(unitNits), identity, hasInverse: true, new(forward), new(inverse),
                ScalarEncodingPreparation.PositiveFloat(scale), transfer);
        }

        private static TransformChromaticity Xy(PluginApi.Chromaticity value) => new(value.X, value.Y);
        private static Mathematics.Chromaticity ToMath(TransformChromaticity value) => new(value.X, value.Y);
    }
}
