using YMM4ColorManagementPlugin.Preview.FrameInputs;
using System.Globalization;
using System.Numerics;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.Planning.ScRgb
{
    internal static class WindowsManagedPreviewDeliveryPlanResolver
    {
        private const float HdrScRgbScale = 100f / 80f;

        public static WindowsManagedPreviewDeliveryPlan Resolve(
            bool transportReady,
            bool colorDeliveryReady,
            PreviewDisplayRouteDecision display,
            WindowsProjectColorSettings project,
            WindowsTimelineCompositeColorState? composite,
            string targetGeneration,
            PreviewToneMappingState toneMappingSettings,
            bool forceClearOutput = false)
        {
            ArgumentNullException.ThrowIfNull(display);
            ArgumentNullException.ThrowIfNull(project);
            var snapshot = WindowsProjectColorSettingsNormalizer.Normalize(WindowsProjectColorSettingsNormalizer.Clone(project));
            var toneMapping = PreviewToneMappingPlanResolver.ResolveNormalized(
                toneMappingSettings, display, snapshot, composite,
                transportReady && (colorDeliveryReady || display.Route == PreviewDisplayRouteKind.MonitorIccSdrIcc));
            return ResolveNormalized(transportReady, colorDeliveryReady, display, snapshot,
                composite, targetGeneration, toneMapping, forceClearOutput);
        }

        // 提示段階には、このフレームについて確定した共通計画をそのまま渡す。
        // 設定を受ける上のオーバーロードは、単体の CPU 評価と参照計算で使う。
        internal static WindowsManagedPreviewDeliveryPlan ResolveNormalized(
            bool transportReady,
            bool colorDeliveryReady,
            PreviewDisplayRouteDecision display,
            WindowsProjectColorSettings snapshot,
            WindowsTimelineCompositeColorState? composite,
            string targetGeneration,
            PreviewToneMappingPlan toneMapping,
            bool forceClearOutput = false)
        {
            ArgumentNullException.ThrowIfNull(display);
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(toneMapping);
            var profile = WindowsInputMappingResolver.ParseProfile(snapshot.DefaultOutputProfile);
            var projectRange = ProjectDynamicRangeClassifier.Classify(snapshot.DefaultOutputProfile);
            var outputGamut = profile switch
            {
                ColorProfileId.SdrBt709 or ColorProfileId.Srgb => ProjectPreviewPixelGamut.LinearBt709,
                _ => ProjectPreviewPixelGamut.LinearBt2020,
            };
            var canonical = composite?.IsWorkingRgb == true;
            var hdrDeliveryReady = colorDeliveryReady
                && display.Route == PreviewDisplayRouteKind.HdrScRgb;
            var sdrAcmDeliveryReady = colorDeliveryReady
                && display.Route == PreviewDisplayRouteKind.SdrAcmScRgb;

            var deliveryKind = ResolveDeliveryKind(projectRange, hdrDeliveryReady);
            var preserveExtended = (sdrAcmDeliveryReady || hdrDeliveryReady)
                && outputGamut == ProjectPreviewPixelGamut.LinearBt2020
                && (deliveryKind != PreviewDeliveryKind.HdrProjectToSdrDisplayFallback
                    || sdrAcmDeliveryReady);
            var originalMaxSceneValue = ResolveMaxSceneValue(
                deliveryKind,
                display.Route,
                snapshot.DefaultSdrWhiteNits,
                snapshot.DefaultHdrPeakNits);
            var inputMaxSceneValue = toneMapping.Apply
                ? (float)(toneMapping.SourcePeakNits / WindowsWorkingPixelContext.Canonical.UnitNits)
                : originalMaxSceneValue;
            var maxSceneValue = toneMapping.Apply
                ? (float)(toneMapping.TargetPeakNits / WindowsWorkingPixelContext.Canonical.UnitNits)
                : originalMaxSceneValue;
            var scRgbScale = toneMapping.Apply
                ? display.Route == PreviewDisplayRouteKind.HdrScRgb ? HdrScRgbScale
                    : (float)(100d / toneMapping.TargetPeakNits)
                : ResolveScRgbScale(
                deliveryKind,
                display.Parameters.SdrWhiteLevelNits,
                originalMaxSceneValue);
            var reason = forceClearOutput
                ? "display-contract-unavailable-clear"
                : ResolveReason(
                    transportReady,
                    canonical,
                    display.Route,
                    projectRange,
                    sdrAcmDeliveryReady,
                    hdrDeliveryReady,
                    display.Parameters.SdrWhiteLevelNits.HasValue);
            var applyPixels = !forceClearOutput && transportReady && canonical;
            var clearOutput = forceClearOutput || transportReady && !canonical;
            var generation = string.Join(
                "|",
                targetGeneration,
                snapshot.DefaultOutputProfile,
                snapshot.DefaultSdrWhiteNits.ToString("0.########", CultureInfo.InvariantCulture),
                snapshot.DefaultHdrPeakNits.ToString("0.########", CultureInfo.InvariantCulture),
                projectRange,
                deliveryKind,
                outputGamut,
                colorDeliveryReady,
                preserveExtended,
                inputMaxSceneValue.ToString("0.########", CultureInfo.InvariantCulture),
                maxSceneValue.ToString("0.########", CultureInfo.InvariantCulture),
                scRgbScale.ToString("0.########", CultureInfo.InvariantCulture),
                toneMapping.GenerationKey,
                FormatNullable(display.Parameters.SdrWhiteLevelNits),
                FormatNullable(display.Parameters.MinLuminanceNits),
                FormatNullable(display.Parameters.MaxLuminanceNits),
                FormatNullable(display.Parameters.MaxFullFrameLuminanceNits),
                composite?.ContentFingerprint ?? "unavailable");

            return new WindowsManagedPreviewDeliveryPlan(
                applyPixels,
                clearOutput,
                deliveryKind,
                projectRange,
                outputGamut,
                preserveExtended,
                inputMaxSceneValue,
                maxSceneValue,
                scRgbScale,
                toneMapping,
                generation,
                reason,
                display.Parameters.ObservedMode,
                snapshot.DefaultSdrWhiteNits,
                snapshot.DefaultHdrPeakNits,
                display.Parameters.SdrWhiteLevelNits,
                display.Parameters.MinLuminanceNits,
                display.Parameters.MaxLuminanceNits,
                display.Parameters.MaxFullFrameLuminanceNits);
        }

        public static Vector4 TransformPremultiplied(Vector4 input, WindowsManagedPreviewDeliveryPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            if (plan.ClearOutput)
            {
                return Vector4.Zero;
            }

            if (!plan.ApplyPixels)
            {
                return input;
            }

            if (!plan.ToneMapping.Apply)
            {
                return new Vector4(Bt2020ToBt709(new Vector3(input.X, input.Y, input.Z)) * plan.ScRgbScale, input.W);
            }

            if (input == Vector4.Zero)
            {
                return input;
            }

            var alpha = input.W;
            var straight2020 = new Vector3(input.X, input.Y, input.Z) / input.W;
            var scene2020 = straight2020;
            if (plan.ToneMapping.Apply)
            {
                var mapped = plan.ToneMapping.Algorithm switch
                {
                    PreviewToneMappingAlgorithmKind.Bt2020RgbClip =>
                        PreviewColorVolumeMapping.ClipBt2020Rgb(scene2020, plan.ToneMapping.TargetPeakNits),
                    PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation =>
                        plan.ToneMapping.TargetColorVolume is not null
                            ? PreviewColorVolumeMapping.AdaptHlgReferenceDisplay(
                                scene2020,
                                plan.ToneMapping.TargetPeakNits,
                                plan.ToneMapping.TargetColorVolume)
                            : default,
                    _ when plan.ToneMapping.TargetColorVolume is not null =>
                        PreviewColorVolumeMapping.Transform(
                            scene2020,
                            plan.ToneMapping.Parameters,
                            plan.ToneMapping.TargetColorVolume,
                            plan.ToneMapping.Algorithm),
                    _ => default,
                };
                scene2020 = mapped.Success ? mapped.LinearBt2020 : ExceptionalTone(straight2020, plan.ToneMapping);
            }
            var scRgb = Bt2020ToBt709(scene2020) * plan.ScRgbScale;
            scRgb *= alpha;
            return new Vector4(scRgb, alpha);
        }

        private static Vector3 ExceptionalTone(Vector3 value, PreviewToneMappingPlan tone)
        {
            var y = 100 * Vector3.Dot(value, new(.2627f, .6780f, .0593f));
            if (tone.Algorithm == PreviewToneMappingAlgorithmKind.Bt2020RgbClip)
            {
                return Vector3.Clamp(value, Vector3.Zero, new((float)(tone.TargetPeakNits / 100)));
            }

            if (tone.Algorithm == PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale)
            {
                var display = tone.TargetColorVolume!.ToDisplayNormalized(value);
                var e = tone.TargetPeakNits * Math.Max(display.X, Math.Max(display.Y, display.Z));
                return value * (float)(Bt2390ToneMapping.EvaluateLuminance(e, tone.Parameters) / e);
            }
            if (tone.Algorithm == PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression)
            {
                var d = Math.Min(y, tone.SourcePeakNits);
                return value * (float)(d / y) * (float)(Bt2390ToneMapping.EvaluateLuminance(y, tone.Parameters) / d);
            }
            var source = Vector3.Max(value, Vector3.Zero);
            y = 100 * Vector3.Dot(source, new(.2627f, .6780f, .0593f));
            var gamma = 1.2 + .42 * Math.Log10(tone.TargetPeakNits / 1000);
            var target = Math.Min(tone.TargetPeakNits * Math.Pow(Math.Min(y, 1000) / 1000, gamma / 1.2), tone.TargetPeakNits * (1 - .0001));
            return source * (float)(target / y);
        }

        private static PreviewDeliveryKind ResolveDeliveryKind(
            ProjectDynamicRangeKind projectRange,
            bool hdrDeliveryReady) => (projectRange, hdrDeliveryReady) switch
            {
                (ProjectDynamicRangeKind.Sdr, true) => PreviewDeliveryKind.SdrProjectToHdrDisplay,
                (ProjectDynamicRangeKind.Hdr, true) => PreviewDeliveryKind.HdrProjectToHdrDisplay,
                (ProjectDynamicRangeKind.Hdr, false) => PreviewDeliveryKind.HdrProjectToSdrDisplayFallback,
                _ => PreviewDeliveryKind.SdrProjectToSdrDisplay,
            };

        private static float ResolveMaxSceneValue(
            PreviewDeliveryKind kind,
            PreviewDisplayRouteKind displayRoute,
            double sdrWhiteNits,
            double hdrPeakNits) => kind switch
            {
                PreviewDeliveryKind.SdrProjectToSdrDisplay or PreviewDeliveryKind.SdrProjectToHdrDisplay =>
                    (float)Math.Clamp(sdrWhiteNits / WindowsWorkingPixelContext.Canonical.UnitNits, 0.01, 100),
                PreviewDeliveryKind.HdrProjectToSdrDisplayFallback
                    when displayRoute is PreviewDisplayRouteKind.MonitorIccSdrIcc
                        or PreviewDisplayRouteKind.SdrAcmScRgb =>
                    (float)Math.Clamp(sdrWhiteNits / WindowsWorkingPixelContext.Canonical.UnitNits, 0.01, 100),
                PreviewDeliveryKind.HdrProjectToHdrDisplay =>
                    (float)Math.Clamp(hdrPeakNits / WindowsWorkingPixelContext.Canonical.UnitNits, 0.01, 100),
                _ => 1f,
            };

        private static float ResolveScRgbScale(
            PreviewDeliveryKind kind,
            double? osSdrWhiteNits,
            float maxSceneValue) => kind switch
            {
                PreviewDeliveryKind.SdrProjectToSdrDisplay =>
                    1f / Math.Max(maxSceneValue, 0.00000001f),
                PreviewDeliveryKind.HdrProjectToSdrDisplayFallback =>
                    1f / Math.Max(maxSceneValue, 0.00000001f),
                PreviewDeliveryKind.SdrProjectToHdrDisplay =>
                    (float)(NormalizeOsSdrWhiteNits(osSdrWhiteNits) / 80d) / Math.Max(maxSceneValue, 0.00000001f),
                PreviewDeliveryKind.HdrProjectToHdrDisplay => HdrScRgbScale,
                _ => 1f,
            };

        private static double NormalizeOsSdrWhiteNits(double? value) =>
            value is > 0 and <= 10000 && double.IsFinite(value.Value) ? value.Value : 80d;

        private static string ResolveReason(
            bool transportReady,
            bool canonical,
            PreviewDisplayRouteKind displayRoute,
            ProjectDynamicRangeKind projectRange,
            bool sdrAcmDeliveryReady,
            bool hdrDeliveryReady,
            bool hasOsSdrWhite) => !transportReady
                ? "fp16-scrgb-transport-unavailable"
                : !canonical
                    ? "transient-context-clear"
                    : hdrDeliveryReady
                        ? projectRange == ProjectDynamicRangeKind.Hdr
                            ? "hdr-project-scene-referred"
                            : hasOsSdrWhite
                                ? "sdr-project-hdr-os-white"
                                : "sdr-project-hdr-nominal-80nit-fallback"
                        : displayRoute switch
                        {
                            PreviewDisplayRouteKind.SdrAcmScRgb when sdrAcmDeliveryReady =>
                                projectRange == ProjectDynamicRangeKind.Hdr
                                    ? "hdr-project-to-sdr-project-white"
                                    : "sdr-acm-relative-white",
                            PreviewDisplayRouteKind.SdrAcmScRgb => "sdr-acm-tag-unavailable-conservative-sdr",
                            PreviewDisplayRouteKind.HdrScRgb => "hdr-tag-unavailable-conservative-sdr",
                            PreviewDisplayRouteKind.MonitorIccSdrIcc => projectRange == ProjectDynamicRangeKind.Hdr
                                ? "hdr-project-to-legacy-sdr-project-white"
                                : "standard-sdr-fp16-clipped",
                            _ => "display-mode-unknown-conservative-sdr",
                        };

        private static Vector3 Bt2020ToBt709(Vector3 value) => new(
            1.6605f * value.X - 0.5876f * value.Y - 0.0728f * value.Z,
            -0.1246f * value.X + 1.1329f * value.Y - 0.0083f * value.Z,
            -0.0182f * value.X - 0.1006f * value.Y + 1.1187f * value.Z);

        private static bool IsFinite(Vector4 value) =>
            float.IsFinite(value.X)
            && float.IsFinite(value.Y)
            && float.IsFinite(value.Z)
            && float.IsFinite(value.W);

        private static string FormatNullable(double? value) => value?.ToString(
            "0.########",
            CultureInfo.InvariantCulture) ?? "unavailable";
    }
}
