// 表示経路へ渡す輝度条件、scRGB 倍率、拡張値の扱いと共通トーン計画を保持する。
using YMM4ColorManagementPlugin.Preview.FrameInputs;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.Planning.ScRgb
{
    internal sealed record WindowsManagedPreviewDeliveryPlan(
        bool ApplyPixels,
        bool ClearOutput,
        PreviewDeliveryKind DeliveryKind,
        ProjectDynamicRangeKind ProjectDynamicRange,
        ProjectPreviewPixelGamut ProjectOutputGamut,
        bool PreserveExtendedScRgb,
        float InputMaxSceneValue,
        float MaxSceneValue,
        float ScRgbScale,
        PreviewToneMappingPlan ToneMapping,
        string GenerationKey,
        string Reason,
        PreviewDisplayModeKind DisplayMode,
        double ProjectSdrWhiteNits,
        double ProjectHdrPeakNits,
        double? OsSdrWhiteNits,
        double? DisplayMinLuminanceNits,
        double? DisplayMaxLuminanceNits,
        double? DisplayMaxFullFrameLuminanceNits);
}
