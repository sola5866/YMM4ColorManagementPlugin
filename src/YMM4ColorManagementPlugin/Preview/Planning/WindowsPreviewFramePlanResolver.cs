using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.Planning.ScRgb;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.Planning
{
    internal static class WindowsDisplayFramePlanResolver
    {
        internal static WindowsDisplayFramePlan Resolve(
            ManagedPreviewFrameFacts context,
            PreviewToneMappingState settings,
            PreviewDisplayRouteDecision decision, bool transportReady, bool colorDeliveryReady, bool targetFormatKnown, string targetGeneration,
            bool monitorIccBaseTransformApplies = false,
            bool monitorIccDirectAvailable = false)
        {
            if (context.Width <= 0 || context.Height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(context), "The admitted preview frame has empty bounds.");
            }

            var managed = decision.Route is PreviewDisplayRouteKind.SdrAcmScRgb or PreviewDisplayRouteKind.HdrScRgb;
            var project = new WindowsProjectColorSettings
            {
                DefaultOutputProfile = context.ProjectOutputProfile,
                DefaultSdrWhiteNits = context.ProjectSdrWhiteNits,
                DefaultHdrPeakNits = context.ProjectHdrPeakNits,
            };
            var composite = new WindowsTimelineCompositeColorState(context.IsWorkingRgb,
                context.MustNotReExpand, context.ContentFingerprint, context.ContentPeakNits);
            // 1回の表示で使う正規化済み設定を、トーンと出力変換で共用する。
            var normalized = WindowsProjectColorSettingsNormalizer.Normalize(
                managed ? project : WindowsProjectColorSettingsNormalizer.Clone(project));
            var tone = PreviewToneMappingPlanResolver.ResolveNormalized(settings, decision, normalized, composite,
                targetFormatKnown
                    && (transportReady || decision.Route == PreviewDisplayRouteKind.MonitorIccSdrIcc));
            var delivery = managed
                ? WindowsManagedPreviewDeliveryPlanResolver.ResolveNormalized(transportReady,
                    colorDeliveryReady, decision, normalized, composite, targetGeneration,
                    tone, forceClearOutput: !transportReady)
                : null;
            MonitorIccSdrFramePlan? monitorIccDelivery = null;
            if (decision.Route == PreviewDisplayRouteKind.MonitorIccSdrIcc)
            {
                // モニター ICC と sRGB の代替経路は、どちらも表示白を基準とした相対値を受け取る。
                // プロジェクトのプロファイルによらず、各経路へ渡す前に一度だけ正規化する。
                if (tone.Apply)
                {
                    tone = tone with
                    {
                        OutputScale = (float)(100d / tone.TargetPeakNits),
                        GenerationKey = tone.GenerationKey + "|relative-sdr"
                    };
                }

                var direct = MonitorIccSdrDirectPreviewPlanResolver.Resolve(
                    context.DirectWideGamutEnabled && monitorIccDirectAvailable, context.MonitorIccEnabled,
                    monitorIccBaseTransformApplies, decision.Parameters.MonitorProfileGeneration);
                var appearance = direct.UseDirectLinearBt2020 && !tone.Apply
                    ? WindowsProjectPreviewAppearanceResolver.Resolve(context.AppearanceEnabled, project, new(composite))
                    : null;
                var source = appearance?.ApplyPixels == true && appearance.OutputGamut == ProjectPreviewPixelGamut.LinearBt709
                    ? MonitorIccSdrMonitorSourceProfile.LinearBt709 : MonitorIccSdrMonitorSourceProfile.LinearBt2020;
                monitorIccDelivery = new MonitorIccSdrFramePlan(context.MonitorIccEnabled, context.MonitorIccEnabled,
                    context.DirectWideGamutEnabled,
                    decision.Parameters.MonitorProfile,
                    GetMonitorIccDirectGenerationKey(targetGeneration, decision), direct, appearance, source,
                    project.DefaultOutputProfile, project.DefaultHdrPeakNits, composite.IsWorkingRgb,
                    composite.MaxPeakNits, composite.MustNotReExpand);
            }
            return new WindowsDisplayFramePlan(settings, delivery?.ProjectSdrWhiteNits ?? project.DefaultSdrWhiteNits, tone, delivery, monitorIccDelivery);
        }

        internal static string GetMonitorIccDirectGenerationKey(string targetGeneration, PreviewDisplayRouteDecision decision) =>
            string.Join("|", targetGeneration, decision.Parameters.MonitorProfileGeneration);
    }
}
