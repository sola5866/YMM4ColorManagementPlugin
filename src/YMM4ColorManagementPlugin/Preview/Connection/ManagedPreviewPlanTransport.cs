// コンポーネント間で交換する名前付き項目と、各段階が使う型付きの表示計画を相互に変換する。
using VolumeData = ((double, double, double, double, double, double, double, double, double), double, double, string, string);
using AppearanceData = (bool, int, float, string, string, double, string, string, bool);
using System.Numerics;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.Planning;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.Planning.ScRgb;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.Connection
{
    internal static class ManagedPreviewPlanTransport
    {
        private static T Read<T>(PreviewDisplayFeature plan, string name) =>
            plan(name) is T value ? value : throw new InvalidOperationException($"Invalid preview plan field {name}.");

        private static object? PackVolume(TargetColorVolumeDescriptor? volume) => volume is null ? null :
            ((volume.Bt2020ToDisplayNormalized.M11, volume.Bt2020ToDisplayNormalized.M12, volume.Bt2020ToDisplayNormalized.M13,
              volume.Bt2020ToDisplayNormalized.M21, volume.Bt2020ToDisplayNormalized.M22, volume.Bt2020ToDisplayNormalized.M23,
              volume.Bt2020ToDisplayNormalized.M31, volume.Bt2020ToDisplayNormalized.M32, volume.Bt2020ToDisplayNormalized.M33),
             volume.MinLuminanceNits, volume.TargetPeakLuminanceNits, volume.Provenance, volume.GenerationKey);

        internal static PreviewDisplayFeature Pack(WindowsDisplayFramePlan plan, ManagedPreviewFrameUpdate update) => name => name switch
        {
            "frame-update" => update,
            "white" => plan.ProjectSdrWhiteNits,
            "tone" => PackTone(plan.CommonTone),
            "volume" => PackVolume(plan.CommonTone.TargetColorVolume),
            "sc-rgb" when plan.ManagedDelivery is { } display =>
                (display.ApplyPixels, display.ClearOutput, (int)display.DeliveryKind, (int)display.ProjectDynamicRange,
                 (int)display.ProjectOutputGamut, display.PreserveExtendedScRgb, display.InputMaxSceneValue, display.MaxSceneValue,
                 display.ScRgbScale, display.GenerationKey, display.Reason, (int)display.DisplayMode, display.ProjectSdrWhiteNits,
                 display.ProjectHdrPeakNits, display.OsSdrWhiteNits, display.DisplayMinLuminanceNits, display.DisplayMaxLuminanceNits,
                 display.DisplayMaxFullFrameLuminanceNits),
            "icc" when plan.MonitorIccDelivery is { } monitor =>
                (monitor.IdentityEnabled, monitor.MonitorIccEnabled, monitor.DirectEnabled, monitor.DirectGeneration,
                 (int)monitor.DirectSourceProfile, monitor.ProjectOutputProfile, monitor.ProjectHdrPeakNits,
                 monitor.CanonicalInput, monitor.ContentPeakNits, monitor.MustNotReExpand),
            "icc-direct" when plan.MonitorIccDelivery is { Direct: var direct } =>
                (direct.UseDirectLinearBt2020, direct.BypassPreviewSrgbEncodingShader, (int)direct.SourceProfile,
                 direct.MonitorProfileKey, direct.SourceRenderingIntent, direct.DestinationRenderingIntent, direct.AlphaMode, direct.Reason),
            "appearance" when plan.MonitorIccDelivery?.Appearance is { } appearance =>
                (appearance.ApplyPixels, (int)appearance.OutputGamut, appearance.SceneWhiteScale, appearance.GenerationKey,
                 appearance.Reason, appearance.ProjectSdrWhiteNits, appearance.Backend, appearance.CompositeFingerprint, appearance.RequiresFloatTimelineMaterialization),
            _ => null,
        };

        private static object PackTone(PreviewToneMappingPlan tone)
        {
            var p = tone.Parameters;
            return (tone.Apply, tone.OperatorId, tone.SourcePeakNits, tone.TargetPeakNits, (int)tone.Algorithm,
                tone.GenerationKey, tone.Reason, tone.OutputScale,
                (p.SourcePeakNits, p.TargetPeakNits, p.SourceBlackNits, p.TargetBlackNits, p.SourceBlackPq, p.SourcePeakPq,
                 p.MinimumLuminance, p.MaximumLuminance, p.KneeStart));
        }

        internal static WindowsDisplayFramePlan Unpack(PreviewDisplayFeature plan, PreviewToneMappingState settings, PreviewDisplayRouteDecision target)
        {
            var (apply, op, source, peak, algorithm, generation, reason, scale, p) =
                Read<(bool, string, double, double, int, string, string, float,
                    (double, double, double, double, double, double, double, double, double))>(plan, "tone");
            TargetColorVolumeDescriptor? volume = plan("volume") is
                VolumeData v
                ? new(new(v.Item1.Item1, v.Item1.Item2, v.Item1.Item3, v.Item1.Item4, v.Item1.Item5, v.Item1.Item6,
                    v.Item1.Item7, v.Item1.Item8, v.Item1.Item9), v.Item2, v.Item3, v.Item4, v.Item5)
                : null;
            var tone = new PreviewToneMappingPlan(apply, op, source, peak, (PreviewToneMappingAlgorithmKind)algorithm,
                new(p.Item1, p.Item2, p.Item3, p.Item4, p.Item5, p.Item6, p.Item7, p.Item8, p.Item9), volume, generation, reason, scale);
            return target.RequiresScRgb
                ? new(settings, Read<double>(plan, "white"), tone, ReadScRgb(plan, tone))
                : new(settings, Read<double>(plan, "white"), tone, null, ReadIcc(plan, target));
        }

        private static WindowsManagedPreviewDeliveryPlan ReadScRgb(PreviewDisplayFeature plan, PreviewToneMappingPlan tone)
        {
            var (apply, clear, delivery, range, gamut, extended, input, output, scale, generation, reason, mode,
                white, peak, osWhite, min, max, full) =
                Read<(bool, bool, int, int, int, bool, float, float, float, string, string, int,
                    double, double, double?, double?, double?, double?)>(plan, "sc-rgb");
            return new(apply, clear, (PreviewDeliveryKind)delivery, (ProjectDynamicRangeKind)range, (ProjectPreviewPixelGamut)gamut,
                extended, input, output, scale, tone, generation, reason, (PreviewDisplayModeKind)mode, white, peak, osWhite, min, max, full);
        }

        private static MonitorIccSdrFramePlan ReadIcc(PreviewDisplayFeature plan, PreviewDisplayRouteDecision target)
        {
            var (identity, icc, directEnabled, generation, sourceProfile, project, peak, canonical, contentPeak, mustNotReExpand) =
                Read<(bool, bool, bool, string, int, string, double, bool, double, bool)>(plan, "icc");
            var (use, bypass, source, key, sourceIntent, targetIntent, alpha, reason) =
                Read<(bool, bool, int, string, string, string, string, string)>(plan, "icc-direct");
            ProjectPreviewAppearancePlan? appearance = plan("appearance") is
                AppearanceData a
                ? new(a.Item1, (ProjectPreviewPixelGamut)a.Item2, a.Item3, a.Item4, a.Item5, a.Item6, a.Item7, a.Item8, a.Item9)
                : null;
            return new(identity, icc, directEnabled, target.Parameters.MonitorProfile, generation,
                new(use, bypass, (MonitorIccSdrMonitorSourceProfile)source, key, sourceIntent, targetIntent, alpha, reason),
                appearance, (MonitorIccSdrMonitorSourceProfile)sourceProfile, project, peak, canonical, contentPeak, mustNotReExpand);
        }
    }
}
