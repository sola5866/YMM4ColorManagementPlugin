using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using System.Numerics;

namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal static class PreviewColorVolumeMapping
    {
        private const int SearchIterations = 12;
        private const double Epsilon = 1e-8;
        private const double DisplayRgbNegativeTolerance = 3e-5;
        private static readonly Vector3 Luminance = new(0.2627f, 0.6780f, 0.0593f);

        public static PreviewColorVolumeMappingResult Transform(
            Vector3 straightLinearBt2020,
            in Bt2390ToneMappingParameters tone,
            TargetColorVolumeDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!IsFinite(straightLinearBt2020))
            {
                return Failed("nonfinite-input");
            }

            var yNits = 100.0 * Vector3.Dot(straightLinearBt2020, Luminance);
            if (!double.IsFinite(yNits) || yNits < -Epsilon)
            {
                return Failed("negative-luminance");
            }

            if (yNits <= Epsilon)
            {
                return new(Vector3.Zero, 1, 1, 1, true, "opaque-black");
            }

            var domainY = Math.Min(yNits, tone.SourcePeakNits);
            var sourceBounded = straightLinearBt2020 * (float)(domainY / yNits);
            var conditioned = ConditionForPq(sourceBounded, domainY, tone.SourcePeakNits);
            if (!conditioned.Success)
            {
                return conditioned;
            }

            var mappedY = Bt2390ToneMapping.MapLuminance(yNits, tone);
            var mapped = conditioned.LinearBt2020 * (float)(mappedY / domainY);
            // 輝度調整後の色が表示先の色体積に収まれば、丸め誤差を伴う PQ への往復変換を省く。
            var mappedResult = descriptor.Contains(mapped, DisplayRgbNegativeTolerance)
                ? GuardSignalPeak(mapped, descriptor, 1, "target-volume-identity")
                : CompressChroma(mapped, mappedY, descriptor);
            return mappedResult with
            {
                InputConditioningScale = conditioned.InputConditioningScale
            };
        }

        public static PreviewColorVolumeMappingResult Transform(
            Vector3 straightLinearBt2020,
            in Bt2390ToneMappingParameters tone,
            TargetColorVolumeDescriptor descriptor,
            PreviewToneMappingAlgorithmKind algorithm) => algorithm switch
            {
                PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale =>
                    TransformEquivalentWhiteRgbScale(straightLinearBt2020, tone, descriptor),
                PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression =>
                    Transform(straightLinearBt2020, tone, descriptor),
                PreviewToneMappingAlgorithmKind.Bt2020RgbClip =>
                    Failed("bt2020-rgb-clip-requires-target-peak"),
                PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation =>
                    Failed("hlg-reference-display-adaptation-requires-target-peak"),
                _ => Failed("algorithm-unsupported"),
            };

        private static PreviewColorVolumeMappingResult TransformEquivalentWhiteRgbScale(
            Vector3 value,
            in Bt2390ToneMappingParameters tone,
            TargetColorVolumeDescriptor descriptor)
        {
            if (!IsFinite(value))
            {
                return Failed("nonfinite-input");
            }

            if (value.X < -DisplayRgbNegativeTolerance
                || value.Y < -DisplayRgbNegativeTolerance
                || value.Z < -DisplayRgbNegativeTolerance)
            {
                return Transform(value, tone, descriptor) with
                {
                    Reason = "max-display-rgb-negative-canonical-fallback"
                };
            }

            var display = descriptor.ToDisplayNormalized(value);
            if (!IsFinite(display))
            {
                return Failed("display-rgb-nonfinite");
            }

            var equivalentWhiteNits = descriptor.TargetPeakLuminanceNits
                * Math.Max(display.X, Math.Max(display.Y, display.Z));
            if (!double.IsFinite(equivalentWhiteNits) || equivalentWhiteNits < -Epsilon)
            {
                return Failed("max-display-rgb-invalid");
            }

            if (equivalentWhiteNits <= Epsilon)
            {
                return new(Vector3.Zero, 1, 1, 1, true, "opaque-black");
            }

            var mappedPeakNits = Bt2390ToneMapping.MapLuminance(equivalentWhiteNits, tone);
            var scale = mappedPeakNits / equivalentWhiteNits;
            var mapped = value * (float)scale;
            if (descriptor.Contains(mapped, DisplayRgbNegativeTolerance))
            {
                return new(mapped, 1, 1, scale, true, "max-display-rgb-ratio");
            }

            var mappedY = 100.0 * Vector3.Dot(mapped, Luminance);
            if (!double.IsFinite(mappedY) || mappedY <= Epsilon)
            {
                return Failed("max-display-rgb-mapped-luminance-invalid");
            }

            if (!IsPqDomain(mapped, tone.SourcePeakNits))
            {
                return Transform(value, tone, descriptor) with
                {
                    Reason = "max-display-rgb-nonphysical-input-fallback"
                };
            }

            var compressed = CompressChroma(mapped, mappedY, descriptor);
            return compressed.Success
                ? compressed with
                {
                    InputConditioningScale = 1,
                    SignalPeakScale = compressed.SignalPeakScale * scale,
                    Reason = "max-display-rgb-ratio-colour-volume-compressed",
                }
                : compressed;
        }

        internal static PreviewColorVolumeMappingResult ClipBt2020Rgb(
            Vector3 value,
            double targetPeakLuminanceNits)
        {
            if (!IsFinite(value)
                || !double.IsFinite(targetPeakLuminanceNits)
                || targetPeakLuminanceNits <= 0)
            {
                return Failed("bt2020-rgb-clip-invalid-input");
            }

            var channelMaximum = (float)(targetPeakLuminanceNits / 100.0);
            var clipped = Vector3.Clamp(value, Vector3.Zero, new Vector3(channelMaximum));
            return new(clipped, 1, 1, 1, true, "bt2020-rgb-clipped");
        }

        internal static PreviewColorVolumeMappingResult AdaptHlgReferenceDisplay(
            Vector3 value,
            double targetPeakLuminanceNits,
            TargetColorVolumeDescriptor descriptor) =>
            HlgReferenceDisplayAdaptation.Transform(value, targetPeakLuminanceNits, descriptor);

        internal static PreviewColorVolumeMappingResult FitToTargetColorVolume(
            Vector3 value,
            double luminanceNits,
            TargetColorVolumeDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (!IsFinite(value) || !double.IsFinite(luminanceNits) || luminanceNits < 0)
            {
                return Failed("target-colour-volume-invalid-input");
            }

            if (luminanceNits <= Epsilon)
            {
                return new(Vector3.Zero, 1, 1, 1, true, "opaque-black");
            }

            return descriptor.Contains(value, DisplayRgbNegativeTolerance)
                ? new(value, 1, 1, 1, true, "target-volume-identity")
                : CompressChroma(value, luminanceNits, descriptor);
        }

        private static PreviewColorVolumeMappingResult ConditionForPq(
            Vector3 value,
            double yNits,
            double sourcePeakNits)
        {
            var neutral = new Vector3((float)(yNits / 100.0));
            if (IsPqDomain(value, sourcePeakNits))
            {
                return new(value, 1, 1, 1, true, "input-domain-valid");
            }

            var low = 0.0;
            var high = 1.0;
            for (var index = 0; index < SearchIterations; index++)
            {
                var middle = (low + high) * 0.5;
                var candidate = Vector3.Lerp(neutral, value, (float)middle);
                if (IsPqDomain(candidate, sourcePeakNits))
                {
                    low = middle;
                }
                else
                {
                    high = middle;
                }
            }
            var result = Vector3.Lerp(neutral, value, (float)low);
            return IsPqDomain(result, sourcePeakNits)
                ? new(result, low, 1, 1, true, "input-domain-conditioned")
                : Failed("input-domain-unresolved");
        }

        private static PreviewColorVolumeMappingResult CompressChroma(
            Vector3 value,
            double mappedY,
            TargetColorVolumeDescriptor descriptor)
        {
            var ictcp = ToICtCp(value);
            if (!IsFinite(ictcp))
            {
                return Failed("ictcp-nonfinite");
            }

            if (TryCandidate(ictcp, mappedY, descriptor, out var identity))
            {
                return GuardSignalPeak(identity, descriptor, 1, "target-volume-identity");
            }

            var low = 0.0;
            var high = 1.0;
            var best = Vector3.Zero;
            var found = false;
            for (var index = 0; index < SearchIterations; index++)
            {
                var middle = (low + high) * 0.5;
                var candidateIctcp = new Vector3(ictcp.X, ictcp.Y * (float)middle, ictcp.Z * (float)middle);
                if (TryCandidate(candidateIctcp, mappedY, descriptor, out var candidate))
                {
                    low = middle;
                    best = candidate;
                    found = true;
                }
                else
                {
                    high = middle;
                }
            }
            if (!found)
            {
                var neutralIctcp = new Vector3(ictcp.X, 0, 0);
                if (!TryCandidate(neutralIctcp, mappedY, descriptor, out best))
                {
                    return Failed("target-colour-volume-unresolved");
                }

                low = 0;
            }
            return GuardSignalPeak(best, descriptor, low, "target-volume-compressed");
        }

        private static bool TryCandidate(
            Vector3 ictcp,
            double mappedY,
            TargetColorVolumeDescriptor descriptor,
            out Vector3 candidate)
        {
            candidate = FromICtCp(ictcp);
            if (!IsFinite(candidate))
            {
                return false;
            }

            var y = 100.0 * Vector3.Dot(candidate, Luminance);
            if (!double.IsFinite(y) || y <= Epsilon)
            {
                return false;
            }

            candidate *= (float)(mappedY / y);
            return descriptor.Contains(candidate, 3e-5);
        }

        private static PreviewColorVolumeMappingResult GuardSignalPeak(
            Vector3 value,
            TargetColorVolumeDescriptor descriptor,
            double chromaScale,
            string reason)
        {
            var display = descriptor.ToDisplayNormalized(value);
            if (!IsFinite(display))
            {
                return Failed("display-rgb-nonfinite");
            }

            var peak = Math.Max(display.X, Math.Max(display.Y, display.Z));
            var signalScale = peak > 1 ? 1.0 / peak : 1.0;
            var guarded = value * (float)signalScale;
            return descriptor.Contains(guarded, 3e-5)
                ? new(guarded, 1, chromaScale, signalScale, true, reason)
                : Failed("target-colour-volume-unresolved");
        }

        private static bool IsPqDomain(Vector3 linearBt2020, double sourcePeakNits)
        {
            var lms = ToLmsNits(linearBt2020);
            return IsFinite(lms)
                && lms.X >= 0 && lms.X <= 10000.0001
                && lms.Y >= 0 && lms.Y <= 10000.0001
                && lms.Z >= 0 && lms.Z <= 10000.0001;
        }

        private static Vector3 ToICtCp(Vector3 linearBt2020)
        {
            var lms = ToLmsNits(linearBt2020);
            var lp = (float)Bt2390ToneMapping.EncodePq(lms.X);
            var mp = (float)Bt2390ToneMapping.EncodePq(lms.Y);
            var sp = (float)Bt2390ToneMapping.EncodePq(lms.Z);
            return new Vector3(
                0.5f * lp + 0.5f * mp,
                1.61376953125f * lp - 3.323486328125f * mp + 1.709716796875f * sp,
                4.378173828125f * lp - 4.24560546875f * mp - 0.132568359375f * sp);
        }

        private static Vector3 FromICtCp(Vector3 ictcp)
        {
            var lp = ictcp.X + 0.008609037f * ictcp.Y + 0.111029625f * ictcp.Z;
            var mp = ictcp.X - 0.008609037f * ictcp.Y - 0.111029625f * ictcp.Z;
            var sp = ictcp.X + 0.560031335f * ictcp.Y - 0.320627175f * ictcp.Z;
            var l = Bt2390ToneMapping.DecodePq(lp);
            var m = Bt2390ToneMapping.DecodePq(mp);
            var s = Bt2390ToneMapping.DecodePq(sp);
            return new Vector3(
                (float)((3.43660669 * l - 2.50645212 * m + 0.06984543 * s) / 100.0),
                (float)((-0.79132956 * l + 1.98360045 * m - 0.19227090 * s) / 100.0),
                (float)((-0.02594990 * l - 0.09891371 * m + 1.12486361 * s) / 100.0));
        }

        private static Vector3 ToLmsNits(Vector3 value) => new(
            100f * (1688f * value.X + 2146f * value.Y + 262f * value.Z) / 4096f,
            100f * (683f * value.X + 2951f * value.Y + 462f * value.Z) / 4096f,
            100f * (99f * value.X + 309f * value.Y + 3688f * value.Z) / 4096f);

        private static PreviewColorVolumeMappingResult Failed(string reason) =>
            new(Vector3.Zero, 0, 0, 0, false, reason);

        private static bool IsFinite(Vector3 value) =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }
}
