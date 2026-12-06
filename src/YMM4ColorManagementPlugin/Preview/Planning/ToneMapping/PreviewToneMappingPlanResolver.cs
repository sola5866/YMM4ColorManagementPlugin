// 作業 RGB の合成結果と表示先がそろっているときに手法別の係数を準備し、適用できない場合は理由付きの計画を返す。
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using System.Globalization;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal static class PreviewToneMappingPlanResolver
    {
        public const string EquivalentWhiteRgbScaleOperatorId = "Bt2390EquivalentWhiteRgbScale";
        public const string LuminanceIctcpCompressionOperatorId = "Bt2390LuminanceIctcpCompression";
        public const string Bt2020RgbClipOperatorId = "Bt2020RgbClip";
        public const string HlgReferenceDisplayAdaptationOperatorId = "HlgReferenceDisplayAdaptationBt2100";
        public static PreviewToneMappingPlan Resolve(
            PreviewToneMappingState settings,
            PreviewDisplayRouteDecision display,
            WindowsProjectColorSettings project,
            WindowsTimelineCompositeColorState? composite,
            bool previewDeliveryReady = true)
        {
            ArgumentNullException.ThrowIfNull(project);
            var projectSnapshot = WindowsProjectColorSettingsNormalizer.Normalize(WindowsProjectColorSettingsNormalizer.Clone(project));
            return ResolveNormalized(settings, display, projectSnapshot, composite, previewDeliveryReady);
        }

        internal static PreviewToneMappingPlan ResolveNormalized(PreviewToneMappingState settings,
            PreviewDisplayRouteDecision display, WindowsProjectColorSettings projectSnapshot,
            WindowsTimelineCompositeColorState? composite, bool previewDeliveryReady)
        {
            ArgumentNullException.ThrowIfNull(display);

            if (!settings.IsActive)
            {
                return Disabled("disabled-by-user", settings, display, projectSnapshot, composite);
            }

            if (!previewDeliveryReady)
            {
                return Disabled("preview-delivery-unavailable", settings, display, projectSnapshot, composite);
            }

            if (composite?.IsWorkingRgb != true)
            {
                return Disabled("canonical-composite-unavailable", settings, display, projectSnapshot, composite);
            }

            var isHlgAdaptation = settings.Algorithm == PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation;
            if (!settings.IsSupported)
            {
                return Disabled("algorithm-unsupported", settings, display, projectSnapshot, composite);
            }

            var sourcePeakNits = isHlgAdaptation
                ? HlgReferenceDisplayAdaptation.SourcePeakNits
                : projectSnapshot.DefaultHdrPeakNits;
            var targetPeakNits = settings.DisplayPeakLuminanceNits;

            if (isHlgAdaptation)
            {
                if (!HlgReferenceDisplayAdaptation.TryGetSystemGamma(targetPeakNits, out _))
                {
                    return Disabled("hlg-target-peak-invalid", settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits);
                }

                if (!TargetColorVolumeDescriptor.TryCreate(
                        display,
                        targetPeakNits,
                        out var hlgTargetColorVolume,
                        out var hlgTargetReason))
                {
                    return Disabled(hlgTargetReason, settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits);
                }

                return new PreviewToneMappingPlan(
                    true,
                    HlgReferenceDisplayAdaptationOperatorId,
                    sourcePeakNits,
                    targetPeakNits,
                    settings.Algorithm,
                    default,
                    hlgTargetColorVolume,
                    GenerationKey(settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits, "apply"),
                    "hlg-reference-display-adaptation");
            }

            if (settings.Algorithm == PreviewToneMappingAlgorithmKind.Bt2020RgbClip)
            {
                if (targetPeakNits >= sourcePeakNits)
                {
                    return Disabled("target-not-below-source", settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits);
                }

                return new PreviewToneMappingPlan(
                    true,
                    Bt2020RgbClipOperatorId,
                    sourcePeakNits,
                    targetPeakNits,
                    settings.Algorithm,
                    default,
                    null,
                    GenerationKey(settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits, "apply"),
                    "bt2020-rgb-clip");
            }

            if (!TargetColorVolumeDescriptor.TryCreate(
                    display,
                    targetPeakNits,
                    out var targetColourVolume,
                    out var targetReason))
            {
                return Disabled(targetReason, settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits);
            }
            if (!Bt2390ToneMapping.TryCreateParameters(
                    sourcePeakNits,
                    targetPeakNits,
                    out var parameters,
                    targetBlackNits: targetColourVolume!.MinLuminanceNits))
            {
                return Disabled("bt2390-parameters-invalid", settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits);
            }

            return new PreviewToneMappingPlan(
                true,
                OperatorId(settings.Algorithm),
                sourcePeakNits,
                targetPeakNits,
                settings.Algorithm,
                parameters,
                targetColourVolume,
                GenerationKey(settings, display, projectSnapshot, composite, sourcePeakNits, targetPeakNits, "apply"),
                settings.Algorithm switch
                {
                    PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale => "bt2390-equivalent-white-rgb-scale",
                    PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression => "bt2390-luminance-ictcp-compression",
                    PreviewToneMappingAlgorithmKind.Bt2020RgbClip => "bt2020-rgb-clip",
                    _ => "algorithm-unsupported",
                });
        }

        private static PreviewToneMappingPlan Disabled(
            string reason,
            PreviewToneMappingState settings,
            PreviewDisplayRouteDecision display,
            WindowsProjectColorSettings project,
            WindowsTimelineCompositeColorState? composite,
            double sourcePeakNits = 0,
            double targetPeakNits = 0) => new(
                false,
                OperatorId(settings.Algorithm),
                sourcePeakNits,
                targetPeakNits,
                settings.Algorithm,
                default,
                null,
                GenerationKey(settings, display, project, composite, sourcePeakNits, targetPeakNits, reason),
                reason);

        private static string GenerationKey(
            PreviewToneMappingState settings,
            PreviewDisplayRouteDecision display,
            WindowsProjectColorSettings project,
            WindowsTimelineCompositeColorState? composite,
            double sourcePeakNits,
            double targetPeakNits,
            string state) => string.Join(
                "|",
                OperatorId(settings.Algorithm),
                settings.Generation.ToString(CultureInfo.InvariantCulture),
                settings.Method,
                settings.DisplayPeakLuminanceNits.ToString("0.########", CultureInfo.InvariantCulture),
                display.Generation,
                project.DefaultOutputProfile,
                project.DefaultSdrWhiteNits.ToString("0.########", CultureInfo.InvariantCulture),
                project.DefaultHdrPeakNits.ToString("0.########", CultureInfo.InvariantCulture),
                composite?.ContentFingerprint ?? "unavailable",
                sourcePeakNits.ToString("0.########", CultureInfo.InvariantCulture),
                targetPeakNits.ToString("0.########", CultureInfo.InvariantCulture),
                state);

        private static string OperatorId(PreviewToneMappingAlgorithmKind algorithm) => algorithm switch
        {
            PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale => EquivalentWhiteRgbScaleOperatorId,
            PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression => LuminanceIctcpCompressionOperatorId,
            PreviewToneMappingAlgorithmKind.Bt2020RgbClip => Bt2020RgbClipOperatorId,
            PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation => HlgReferenceDisplayAdaptationOperatorId,
            _ => EquivalentWhiteRgbScaleOperatorId,
        };
    }
}
