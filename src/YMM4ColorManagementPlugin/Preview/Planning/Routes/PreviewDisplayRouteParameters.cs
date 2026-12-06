// 表示経路で使う Windows の白・輝度・原色・プロファイルの観測値を表示世代とともに渡す。
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.Planning.Routes
{
    internal sealed record PreviewDisplayRouteParameters(
        PreviewDisplayModeKind ObservedMode,
        double? SdrWhiteLevelNits,
        double? MinLuminanceNits,
        double? MaxLuminanceNits,
        double? MaxFullFrameLuminanceNits,
        System.Numerics.Vector2? RedPrimary,
        System.Numerics.Vector2? GreenPrimary,
        System.Numerics.Vector2? BluePrimary,
        System.Numerics.Vector2? WhitePoint,
        string DisplayChromaticityReason,
        MonitorColorProfileDescriptor? MonitorProfile,
        string DisplayGeneration)
    {
        internal string MonitorProfileGeneration => MonitorProfile?.GenerationKey ?? "unavailable";
    }
}
