// CST 設定の更新として通知されるプロパティ名を、実行計画と表示を無効にする判定に渡す。
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings
{
    internal static class CstEditableProperties
    {
        internal static readonly HashSet<string> Names = new(StringComparer.Ordinal)
        {
            "InputWhiteNits",
            "InputHlgPeakNits",
            "InputHlgSystemGamma",
            "InputPqPeakNits",
            "UseProjectPqPeak",
            "OutputPqPeakNits",
            "UseAutomaticInputColor",
            "SourceGamutId",
            "SourceTransferId",
            "SourceGamma",
            "OutputTarget",
            "DestinationGamutId",
            "DestinationTransferId",
            "DestinationGamma",
            "ToneMapping",
            "GamutMapping",
            "GamutCompressionStartPercent",
            "UseSourceTonePeak",
            "ToneInputPeakNits",
            "ToneOutputPeakNits",
            "ClippingLuminanceNits",
            "ToneKneeNits",
            "ToneScale",
            "ToneChannelMixPercent",
            "MobiusAutomatic",
            "RgbClipAutomatic",
            "InputWhiteMode",
            "OutputWhiteMode",
            "OutputWhiteNits",
            "OutputHlgPeakNits",
            "OutputHlgSystemGamma",
            "InputHlgGammaMode",
            "OutputHlgGammaMode",
            "InputLinearUnitNits",
            "OutputLinearUnitNits",
            "SceneWhiteMode",
            "SceneWhiteNits",
        };
    }
}
