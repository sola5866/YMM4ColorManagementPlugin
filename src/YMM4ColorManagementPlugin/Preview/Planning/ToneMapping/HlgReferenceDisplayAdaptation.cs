// 1000 nit の HLG 基準表示を別のピーク輝度へ適応させ、結果が表示先の色体積に収まるよう色度を調整する。
using System.Numerics;

namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal static class HlgReferenceDisplayAdaptation
    {
        public const double SourcePeakNits = 1000.0;
        public const double SourceSystemGamma = 1.2;
        public const double MinimumTargetPeakNits = 400.0;
        public const double MaximumTargetPeakNits = 2000.0;
        private const double Epsilon = 1e-8;
        private const double TargetBoundaryInset = 1e-4;
        private static readonly Vector3 Bt2020Luminance = new(0.2627f, 0.6780f, 0.0593f);

        public static bool TryGetSystemGamma(double targetPeakNits, out double systemGamma)
        {
            systemGamma = 0;
            if (!double.IsFinite(targetPeakNits)
                || targetPeakNits < MinimumTargetPeakNits
                || targetPeakNits > MaximumTargetPeakNits)
            {
                return false;
            }

            systemGamma = 1.2 + 0.42 * Math.Log10(targetPeakNits / SourcePeakNits);
            return double.IsFinite(systemGamma) && systemGamma > 0;
        }

        public static PreviewColorVolumeMappingResult Transform(
            Vector3 sourceDisplayLinearBt2020,
            double targetPeakNits,
            TargetColorVolumeDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!IsFinite(sourceDisplayLinearBt2020)
                || !TryGetSystemGamma(targetPeakNits, out var targetSystemGamma))
            {
                return Failed("hlg-reference-display-adaptation-invalid-input");
            }
            if (sourceDisplayLinearBt2020.X < -Epsilon
                || sourceDisplayLinearBt2020.Y < -Epsilon
                || sourceDisplayLinearBt2020.Z < -Epsilon)
            {
                return new(sourceDisplayLinearBt2020, 1, 1, 1, true,
                    "hlg-reference-display-negative-input-bypass");
            }

            var source = Vector3.Max(sourceDisplayLinearBt2020, Vector3.Zero);
            var sourceLuminanceNits = 100.0 * Vector3.Dot(source, Bt2020Luminance);
            if (!double.IsFinite(sourceLuminanceNits) || sourceLuminanceNits < 0)
            {
                return Failed("hlg-reference-display-adaptation-invalid-luminance");
            }

            if (sourceLuminanceNits <= Epsilon)
            {
                return new(Vector3.Zero, 1, 1, 1, true, "hlg-reference-display-black");
            }

            var domainLuminanceNits = Math.Min(sourceLuminanceNits, SourcePeakNits);
            var targetLuminanceNits = targetPeakNits * Math.Pow(
                domainLuminanceNits / SourcePeakNits,
                targetSystemGamma / SourceSystemGamma);
            targetLuminanceNits = Math.Min(
                targetLuminanceNits,
                targetPeakNits * (1.0 - TargetBoundaryInset));
            if (!double.IsFinite(targetLuminanceNits) || targetLuminanceNits < 0)
            {
                return Failed("hlg-reference-display-adaptation-nonfinite-result");
            }

            var hlgScale = targetLuminanceNits / sourceLuminanceNits;
            var mapped = source * (float)hlgScale;

            if (!IsFinite(mapped))
            {
                return Failed("hlg-reference-display-adaptation-nonfinite-result");
            }

            var fitted = FitToTargetColorVolume(mapped, targetLuminanceNits, descriptor);
            return fitted.Success
                ? fitted with
                {
                    SignalPeakScale = fitted.SignalPeakScale * hlgScale,
                    Reason = sourceLuminanceNits > SourcePeakNits
                        ? "hlg-reference-display-adapted-headroom-guard"
                        : fitted.ChromaScale < 1
                        ? "hlg-reference-display-adapted-colour-volume-compressed"
                        : "hlg-reference-display-adapted",
                }
                : fitted;
        }

        private static PreviewColorVolumeMappingResult FitToTargetColorVolume(
            Vector3 mapped,
            double targetLuminanceNits,
            TargetColorVolumeDescriptor descriptor)
        {
            if (descriptor.Contains(mapped, 3e-5))
            {
                return new(mapped, 1, 1, 1, true, "target-volume-identity");
            }

            var neutral = new Vector3((float)(targetLuminanceNits / 100.0));
            if (!descriptor.Contains(neutral, 3e-5))
            {
                return Failed("hlg-reference-display-target-volume-unresolved");
            }

            var low = 0.0;
            var high = 1.0;
            for (var index = 0; index < 12; index++)
            {
                var middle = (low + high) * 0.5;
                var candidate = Vector3.Lerp(neutral, mapped, (float)middle);
                if (descriptor.Contains(candidate, 3e-5))
                {
                    low = middle;
                }
                else
                {
                    high = middle;
                }
            }
            var fitted = Vector3.Lerp(neutral, mapped, (float)low);
            return new(fitted, 1, low, 1, true, "target-volume-compressed");
        }

        private static PreviewColorVolumeMappingResult Failed(string reason) =>
            new(Vector3.Zero, 0, 0, 0, false, reason);

        private static bool IsFinite(Vector3 value) =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }
}
