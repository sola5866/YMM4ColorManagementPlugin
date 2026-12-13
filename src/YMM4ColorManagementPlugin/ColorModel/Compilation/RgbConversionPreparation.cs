using System.Security.Cryptography;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>RGB 変換を、実行先に依存しない符号化・原色・マッピングの数値計画にします。</summary>
    internal sealed record RgbConversionPreparation(RgbConversionSpace InputSpace, RgbConversionSpace OutputSpace,
        MobiusToneMappingPlan? Tone, GamutMappingPlan? Gamut, ToneMappingKind CompatibilityTone,
        double? CompatibilityWhiteNits, double? ToneOutputPeakNits, bool GamutMapsToBlack)
    {
        // 式を組み立てる利用側だけが符号化計画全体を要求する。固定シェーダーには数値条件を直接渡す。
        internal ColorEncodingPlan Input => InputSpace.Plan;
        internal ColorEncodingPlan Output => OutputSpace.Plan;

        internal static ColorResult<RgbConversionPreparation> TryCreate(ColorSpace? input, ColorSpace target, ColorMapping mapping,
            ColorConversionConditions conditions)
        {
            if (input is null)
            {
                return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.UnknownColor);
            }

            var tone = mapping.Tone;
            bool compatibilityTone = tone.Kind is ToneMappingKind.Ymm4Hlg or ToneMappingKind.Ymm4Pq;
            bool inputRelative = input.Luminance.LinearUnitNits is null;
            bool outputRelative = target.Luminance.LinearUnitNits is null;
            bool gamutUsesPeak = mapping.Gamut.Kind != GamutMappingKind.None && conditions.GamutPeakNits is not null;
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
                if (!TryPrepareTone(tone, out var preparedTone, out var error) || preparedTone is not null &&
                    !preparedTone.TryValidateMatrices(after.CanonicalToRgb.Values, after.RgbToCanonical.Values, out error))
                {
                    return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.Unsupported, error);
                }

                var method = mapping.Gamut;
                // 露出だけのとき、圧縮の要否を決めた出力ピークは画素の上限ではない。
                var tonePeakNits = preparedTone is { Compress: true } ? tone.OutputPeakNits : null;
                var gamutPeakNits = conditions.GamutPeakNits ?? tonePeakNits;
                var black = method.Kind != GamutMappingKind.None && gamutPeakNits is 0;
                GamutMappingPlan? gamut = null;
                if (method.Kind != GamutMappingKind.None && !black)
                {
                    var limit = (float)(gamutPeakNits.GetValueOrDefault() / 100);
                    if (gamutPeakNits.HasValue && (!float.IsFinite(limit) || limit <= 0))
                    {
                        return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.Unsupported, "gamut-peak-outside-float32");
                    }

                    if (!GamutMappingPlan.TryCreate(method.Kind == GamutMappingKind.RgbClip ? 1 : 2,
                        method.StartPercent ?? 0, limit, after.CanonicalToRgb.Values, after.RgbToCanonical.Values,
                        out gamut, out error))
                    {
                        return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.Unsupported, error);
                    }
                }
                return ColorResult<RgbConversionPreparation>.Ok(new(before, after, preparedTone, gamut,
                    compatibilityTone ? tone.Kind : ToneMappingKind.None, compatibilityTone ? conditions.SdrWhiteNits : null,
                    tonePeakNits, black));
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or FormatException or
                InvalidOperationException or NotSupportedException or OverflowException)
            {
                return ColorResult<RgbConversionPreparation>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
        }

        internal static bool TryPrepareTone(ToneMapping tone, out MobiusToneMappingPlan? plan, out string? error)
        {
            plan = null;
            error = null;
            return tone.Kind switch
            {
                ToneMappingKind.RgbClip => MobiusToneMappingPlan.TryCreateRgbClip(tone.OutputPeakNits!.Value, out plan, out error),
                ToneMappingKind.Mobius => MobiusToneMappingPlan.TryCreate(tone.InputPeakNits!.Value,
                    tone.OutputPeakNits!.Value, tone.KneeNits!.Value, Math.Pow(2, tone.ExposureEv!.Value),
                    (100 - tone.HighlightSaturationPercent!.Value) / 100, out plan, out error),
                _ => true,
            };
        }

        private static RgbConversionSpace PrepareSpace(ColorSpace space, double unitNits)
        {
            var primaries = new TransformPrimaries(Xy(space.Primaries.Red), Xy(space.Primaries.Green), Xy(space.Primaries.Blue),
                Xy(space.WhitePoint.Value));
            var matrix = RgbPrimaryMatrix.CreateRgbToXyz(ToMath(primaries.Red), ToMath(primaries.Green), ToMath(primaries.Blue),
                ToMath(primaries.White));
            var (forward, inverse) = ScalarEncodingPreparation.PrepareMatrices(primaries, matrix);
            (double Red, double Green, double Blue)? weights = space.Transfer.UsesRgbGamutLuminance
                ? ScalarEncodingPreparation.HlgWeights(primaries, matrix) : null;
            RgbTransferPreparation.ValidateConstants(space.Transfer);
            // 共有の PQ の式は絶対 nit を返し、HLG は OOTF が 100 nit 単位への変換を担当します。
            double scale = space.Transfer.Kind switch
            {
                TransferFunctionKind.Pq => .01,
                TransferFunctionKind.Hlg => 1,
                _ => unitNits / 100,
            };
            var scaleTo100Nits = ScalarEncodingPreparation.PositiveFloat(scale);
            _ = ScalarEncodingPreparation.PositiveFloat(1.0 / scaleTo100Nits);
            return new(space, unitNits, new(forward), new(inverse), scaleTo100Nits, weights);
        }

        private static TransformChromaticity Xy(PluginApi.Chromaticity value) => new(value.X, value.Y);
        private static Mathematics.Chromaticity ToMath(TransformChromaticity value) => new(value.X, value.Y);
    }

    /// <summary>画素変換に必要な数値を保持し、数式と識別子は参照されたときに一度だけ作ります。</summary>
    internal sealed class RgbConversionSpace(ColorSpace space, double unitNits, Matrix3x3Values forward,
        Matrix3x3Values inverse, float scale, (double Red, double Green, double Blue)? weights)
    {
        private ColorEncodingPlan? plan;
        internal Matrix3x3Values RgbToCanonical { get; } = forward;
        internal Matrix3x3Values CanonicalToRgb { get; } = inverse;
        internal float ScaleTo100Nits { get; } = scale;
        internal HlgOotfParameters? Hlg { get; } = RgbTransferPreparation.PrepareHlg(space.Transfer, weights);
        internal ColorEncodingPlan Plan => Volatile.Read(ref plan) ?? LazyInitializer.EnsureInitialized(ref plan, CreatePlan);

        private ColorEncodingPlan CreatePlan()
        {
            var identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { space, unitNits })));
            var reference = new EncodingReference(DefinitionScope.Item, "sdk8-rgb", identity);
            return new(reference, new(unitNits), identity, hasInverse: true, RgbToCanonical, CanonicalToRgb,
                ScaleTo100Nits, RgbTransferPreparation.Create(space.Transfer, weights));
        }
    }
}
