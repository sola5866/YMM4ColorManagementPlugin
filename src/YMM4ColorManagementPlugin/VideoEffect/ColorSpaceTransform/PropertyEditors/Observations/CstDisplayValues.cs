// 観測した入出力色とトーン状態を画面に渡す不変値。観測から値が決まらない項目は null のまま保持する。
#if YMM4_CST_ADAPTER_WIRE

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
#else
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
#endif
{

    internal sealed record CstDisplayValues
    {
        public double? EditorInputPqPeak
        {
            get; init;
        }
        public double? EditorOutputPqPeak
        {
            get; init;
        }
        public double? EditorSourceGamma
        {
            get; init;
        }
        public double? EditorDestinationGamma
        {
            get; init;
        }
        public double? EditorInputWhite
        {
            get; init;
        }
        public double? EditorHlgPeak
        {
            get; init;
        }
        public double? EditorHlgGamma
        {
            get; init;
        }
        public CstInputDisplay? Input
        {
            get; init;
        }
        public double? EditorToneInputPeak
        {
            get; init;
        }
        public double? EditorToneOutputPeak
        {
            get; init;
        }
        public double? EditorClippingLuminance
        {
            get; init;
        }
        public double? EditorToneKnee
        {
            get; init;
        }
        public CstToneDisplay? Tone
        {
            get; init;
        }
        public bool? ShowOutputHlg
        {
            get; init;
        }
        public double? EditorOutputWhite
        {
            get; init;
        }
        public double? EditorOutputHlgPeak
        {
            get; init;
        }
        public double? EditorOutputHlgGamma
        {
            get; init;
        }
        public double? EditorInputLinearUnitNits
        {
            get; init;
        }
        public double? EditorOutputLinearUnitNits
        {
            get; init;
        }
        public double? EditorSceneWhiteNits
        {
            get; init;
        }
        public string? SourceObservedGamut
        {
            get; init;
        }
        public string? SourceObservedTransfer
        {
            get; init;
        }
        public string? DestinationObservedGamut
        {
            get; init;
        }
        public string? DestinationObservedTransfer
        {
            get; init;
        }
        public string? TimelineGamutName
        {
            get; init;
        }
        public string? TimelineTransferName
        {
            get; init;
        }
        public string? SourceIccProfileKey { get; init; }

        public string? SourceInheritedGamutName
        {
            get; init;
        }
        public string? SourceInheritedTransferName
        {
            get; init;
        }
    }
}
