// 実際の表示計画の適用可否とピーク輝度を、不変のスナップショットとして設定画面や診断側へ公開する。
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.ToneMapping;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery
{
    internal static class PreviewToneMappingRuntimeStatus
    {
        private static PreviewToneMappingRuntimeStatusSnapshot current =
            PreviewToneMappingRuntimeStatusSnapshot.Unavailable;

        public static PreviewToneMappingRuntimeStatusSnapshot Current =>
            Volatile.Read(ref current);

        internal static void Reset() =>
            Volatile.Write(ref current, PreviewToneMappingRuntimeStatusSnapshot.Unavailable);

        public static void Update(
            PreviewDisplaySnapshot display,
            PreviewToneMappingPlan plan,
            double projectSdrWhiteNits,
            PreviewToneMappingState settings) => Update(
                PreviewDisplayRoutePlanner.Resolve(display),
                plan,
                projectSdrWhiteNits,
                settings);

        public static void Update(
            PreviewDisplayRouteDecision display,
            PreviewToneMappingPlan plan,
            double projectSdrWhiteNits,
            PreviewToneMappingState settings)
        {
            ArgumentNullException.ThrowIfNull(display);
            ArgumentNullException.ThrowIfNull(plan);
            ArgumentNullException.ThrowIfNull(settings);
            var monitorPeak = display.Parameters.MaxLuminanceNits;
            Volatile.Write(ref current, new PreviewToneMappingRuntimeStatusSnapshot(
                display.Parameters.ObservedMode,
                monitorPeak,
                plan.Apply,
                plan.SourcePeakNits,
                plan.TargetPeakNits,
                plan.Reason,
                plan.GenerationKey));
        }
    }
}
