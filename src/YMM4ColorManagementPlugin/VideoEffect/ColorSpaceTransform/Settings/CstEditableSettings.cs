using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings
{
    internal sealed class CstEditableSettings
    {
        internal string SourceGamutId = "bt709-d65";
        internal string SourceTransferId = "srgb";
        internal double? SourceGammaOverride;
        internal bool UseDefaultInput = true;
        internal bool UseSourceTonePeak = true;
        internal double InputPqPeakNits = 1000;
        internal double InputWhiteNits = 100, InputHlgSystemGamma = 1.2;
        internal double? InputHlgPeakNitsOverride;
        internal CstWhiteLuminanceMode InputWhiteMode = CstWhiteLuminanceMode.Automatic;
        internal CstHlgGammaMode InputHlgGammaMode;
        internal double? InputLinearUnitNitsOverride;
        internal CstWhiteLuminanceMode SceneWhiteMode = CstWhiteLuminanceMode.Automatic;
        internal double SceneWhiteNits = 100;
        internal string DestinationGamutId = "bt709-d65";
        internal string DestinationTransferId = "srgb";
        internal double? DestinationGammaOverride;
        internal CstOutputTarget OutputTarget = CstOutputTarget.Timeline;
        internal double OutputWhiteNits = 100, OutputHlgSystemGamma = 1.2;
        internal double? OutputHlgPeakNitsOverride;
        internal bool UseProjectPqPeak = true;
        internal double OutputPqPeakNits = 1000;
        internal CstWhiteLuminanceMode OutputWhiteMode = CstWhiteLuminanceMode.Automatic;
        internal CstHlgGammaMode OutputHlgGammaMode;
        internal double? OutputLinearUnitNitsOverride;
        internal ColorSpaceTransformToneMappingMode ToneMapping;
        internal bool MobiusAutomatic, RgbClipAutomatic;
        internal double ToneInputPeakNits = 1000, ToneOutputPeakNits = 100, ClippingLuminanceNits = 100, ToneKneeNits = 50, ToneScale = 1, ToneChannelMixPercent;
        internal ColorSpaceTransformGamutMappingMode GamutMapping;
        internal double GamutCompressionStartPercent = 80;
    }
}
