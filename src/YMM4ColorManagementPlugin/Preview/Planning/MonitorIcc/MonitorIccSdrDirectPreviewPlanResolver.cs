// 機能が有効でプロファイルと描画シーンが確定した場合だけ、sRGB 符号化を省く直接 ICC 計画を選ぶ。
namespace YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc
{
    internal static class MonitorIccSdrDirectPreviewPlanResolver
    {
        public static MonitorIccSdrDirectPreviewPlan Resolve(
            bool featureEnabled,
            bool monitorIccTransformEnabled,
            bool renderSceneResolved,
            string? monitorProfileKey)
        {
            var normalizedProfileKey = monitorProfileKey?.Trim() ?? "";
            var prerequisitesReady = featureEnabled
                && monitorIccTransformEnabled
                && normalizedProfileKey.Length > 0;
            var useDirect = prerequisitesReady && renderSceneResolved;

            var reason = useDirect
                ? "resolved-render-scene-linear-bt2020"
                : ResolveFallbackReason(
                    featureEnabled,
                    monitorIccTransformEnabled,
                    normalizedProfileKey);

            return new MonitorIccSdrDirectPreviewPlan(
                useDirect,
                useDirect,
                useDirect ? MonitorIccSdrMonitorSourceProfile.LinearBt2020 : MonitorIccSdrMonitorSourceProfile.Srgb,
                normalizedProfileKey,
                "RelativeColorimetric",
                "RelativeColorimetric",
                "Premultiplied",
                reason);
        }

        private static string ResolveFallbackReason(
            bool featureEnabled,
            bool monitorIccTransformEnabled,
            string monitorProfileKey)
        {
            if (!featureEnabled)
            {
                return "feature-disabled";
            }

            if (!monitorIccTransformEnabled)
            {
                return "monitor-icc-transform-disabled";
            }

            if (monitorProfileKey.Length == 0)
            {
                return "monitor-profile-unavailable";
            }

            return "render-scene-context-not-resolved";
        }
    }
}
