// 観測した表示モードとトーン計画の状態を渡す。観測前は表示モードが不明で、トーン処理は未適用。
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.ToneMapping
{
    internal sealed record PreviewToneMappingRuntimeStatusSnapshot(
        PreviewDisplayModeKind DisplayMode,
        double? MonitorPeakLuminanceNits,
        bool Apply,
        double SourcePeakNits,
        double TargetPeakNits,
        string Reason,
        string GenerationKey)
    {
        public static PreviewToneMappingRuntimeStatusSnapshot Unavailable
        {
            get;
        } = new(
            PreviewDisplayModeKind.Unknown,
            null,
            false,
            0,
            0,
            "preview-not-observed",
            "unavailable");
    }
}
