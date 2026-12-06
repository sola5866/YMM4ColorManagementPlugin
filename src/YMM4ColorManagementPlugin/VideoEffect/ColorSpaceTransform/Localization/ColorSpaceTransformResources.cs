// CST のプロパティ名、操作案内、失敗理由を、現在の UI カルチャーに対応するリソースから取得する。
using System.Globalization;
using System.Resources;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization
{
    public static class ColorSpaceTransformResources
    {
        internal static string UnsupportedSavedSettings => Get(nameof(UnsupportedSavedSettings));
        public static string UnresolvedMapping => Get(nameof(UnresolvedMapping));
        public static string StandardInputInformation => Get(nameof(StandardInputInformation));
        public static string SceneWhiteUnavailable => Get(nameof(SceneWhiteUnavailable));
        public static string SceneWhiteName => Get(nameof(SceneWhiteName));
        public static string SceneHlgName => Get(nameof(SceneHlgName));
        public static string SceneBt709Name => Get(nameof(SceneBt709Name));
        public static string UseInputWhite => Get(nameof(UseInputWhite));
        public static string UseTimelineWhite => Get(nameof(UseTimelineWhite));
        public static string UseProjectWhite => Get(nameof(UseProjectWhite));
        public static string CalculateHlgGamma => Get(nameof(CalculateHlgGamma));
        public static string HlgInputInherited => Get(nameof(HlgInputInherited));
        public static string HlgTimelineInherited => Get(nameof(HlgTimelineInherited));
        public static string HlgInherited => Get(nameof(HlgInherited));
        public static string SelectionIncludesInherited => Get(nameof(SelectionIncludesInherited));
        public static string UseInputPeakReference => Get(nameof(UseInputPeakReference));
        public static string InputPeakReferenceHelp => Get(nameof(InputPeakReferenceHelp));
        public static string UseTimelinePeak => Get(nameof(UseTimelinePeak));
        public static string UseProjectHdrTargetPeak => Get(nameof(UseProjectHdrTargetPeak));
        public static string UseProjectPeak => Get(nameof(UseProjectPeak));
        public static string PeakSourceName => Get(nameof(PeakSourceName));
        public static string SourceMaxCll => Get(nameof(SourceMaxCll));
        public static string ManualValue => Get(nameof(ManualValue));
        public static string ProjectValue => Get(nameof(ProjectValue));
        public static string ValueUnavailable => Get(nameof(ValueUnavailable));
        public static string ReferenceWhiteName => Get(nameof(ReferenceWhiteName));
        public static string WhiteLuminanceModeName => Get(nameof(WhiteLuminanceModeName));
        public static string AutomaticInputWhite => Get(nameof(AutomaticInputWhite));
        public static string AutomaticTimelineWhite => Get(nameof(AutomaticTimelineWhite));
        public static string AutomaticOutputWhite => Get(nameof(AutomaticOutputWhite));
        public static string MultipleValues => Get(nameof(MultipleValues));
        public static string ReferencePeakName => Get(nameof(ReferencePeakName));

        private static readonly ResourceManager Manager = new(
            "YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorSpaceTransformResources",
            typeof(ColorSpaceTransformResources).Assembly);
        public static CultureInfo? Culture
        {
            get; set;
        }
        public static string MappingAutomatic => Get(nameof(MappingAutomatic));
        public static string MappingManual => Get(nameof(MappingManual));
        public static string InputPqPeakName => Get(nameof(InputPqPeakName));
        public static string OutputPqPeakName => Get(nameof(OutputPqPeakName));
        public static string UseProjectPqPeakName => Get(nameof(UseProjectPqPeakName));
        public static string AutomaticPeakUnavailable => Get(nameof(AutomaticPeakUnavailable));
        public static string GamutSection => Get(nameof(GamutSection));
        public static string GamutSoftCompression => Get(nameof(GamutSoftCompression));
        public static string GamutCompressionStartName => Get(nameof(GamutCompressionStartName));
        public static string GamutCompressionStartDescription => Get(nameof(GamutCompressionStartDescription));
        internal static string Get(string name)
        {
            var culture = Culture ?? YukkuriMovieMaker.Resources.Localization.Texts.Culture ?? CultureInfo.CurrentUICulture;
            if (culture.Name == "ja")
            {
                culture = CultureInfo.GetCultureInfo("ja-JP");
            }

            return Manager.GetString(name, culture) ?? name;
        }

        public static string ProcessingBasisChoice => Get(nameof(ProcessingBasisChoice));
        public static string SourceBasisChoice => Get(nameof(SourceBasisChoice));
        public static string InputBasisName => Get(nameof(InputBasisName));
        public static string InputBasisDescription => Get(nameof(InputBasisDescription));
        public static string InputInformationName => Get(nameof(InputInformationName));
        public static string MixedInputInformation => Get(nameof(MixedInputInformation));
        public static string MixedInheritedValue => Get(nameof(MixedInheritedValue));
        public static string UnavailableInputInformation => Get(nameof(UnavailableInputInformation));
        public static string MixedSourceFacts => Get(nameof(MixedSourceFacts));
        public static string InputInformationFormat => Get(nameof(InputInformationFormat));
        public static string InputModified => Get(nameof(InputModified));
        public static string InputUnmodified => Get(nameof(InputUnmodified));
        public static string UseProjectInputWhiteName => Get(nameof(UseProjectInputWhiteName));
        public static string InputWhiteName => Get(nameof(InputWhiteName));
        public static string UseStandardHlgName => Get(nameof(UseStandardHlgName));
        public static string InputHlgPeakName => Get(nameof(InputHlgPeakName));
        public static string InputHlgGammaName => Get(nameof(InputHlgGammaName));
        public static string UseSourceTonePeakName => Get(nameof(UseSourceTonePeakName));
        public static string UseSourceTonePeakDescription => Get(nameof(UseSourceTonePeakDescription));
        public static string InputLuminanceHint => Get(nameof(InputLuminanceHint));
        public static string PqPeakAutomaticFormat => Get(nameof(PqPeakAutomaticFormat));
        public static string InputSection => Get(nameof(InputSection));
        public static string OutputSection => Get(nameof(OutputSection));
        public static string ToneSection => Get(nameof(ToneSection));
        public static string ClipToOutputGamut => Get(nameof(ClipToOutputGamut));
        public static string ClipToOutputPeak => Get(nameof(ClipToOutputPeak));
        public static string Ymm4HlgToneMapping => Get(nameof(Ymm4HlgToneMapping));
        public static string Ymm4PqToneMapping => Get(nameof(Ymm4PqToneMapping));
        public static string ColorSpaceTransformEffectName => Get(nameof(ColorSpaceTransformEffectName));
        public static string DefaultSelection => Get(nameof(DefaultSelection));
        public static string UnnamedIccProfile => Get(nameof(UnnamedIccProfile));
        public static string InheritedValueUnavailable => Get(nameof(InheritedValueUnavailable));
        public static string EnableToneMappingDescription => Get(nameof(EnableToneMappingDescription));
        public static string EnableToneMappingName => Get(nameof(EnableToneMappingName));
        public static string GammaRangeToolTip => Get(nameof(GammaRangeToolTip));
        public static string GamutMappingDescription => Get(nameof(GamutMappingDescription));
        public static string GamutMappingName => Get(nameof(GamutMappingName));
        public static string InputGammaDescription => Get(nameof(InputGammaDescription));
        public static string InputGammaName => Get(nameof(InputGammaName));
        public static string InputGamutDescription => Get(nameof(InputGamutDescription));
        public static string InputGamutName => Get(nameof(InputGamutName));
        public static string InputPeakDescription => Get(nameof(InputPeakDescription));
        public static string InputPeakName => Get(nameof(InputPeakName));
        public static string InputTransferDescription => Get(nameof(InputTransferDescription));
        public static string InputTransferName => Get(nameof(InputTransferName));
        public static string MappingNone => Get(nameof(MappingNone));
        public static string NotFoundFormat => Get(nameof(NotFoundFormat));
        public static string OutputGammaDescription => Get(nameof(OutputGammaDescription));
        public static string OutputGammaName => Get(nameof(OutputGammaName));
        public static string OutputGamutDescription => Get(nameof(OutputGamutDescription));
        public static string OutputGamutName => Get(nameof(OutputGamutName));
        public static string OutputPeakDescription => Get(nameof(OutputPeakDescription));
        public static string OutputPeakName => Get(nameof(OutputPeakName));
        public static string OutputTransferDescription => Get(nameof(OutputTransferDescription));
        public static string OutputTransferName => Get(nameof(OutputTransferName));
        public static string ToneMappingDescription => Get(nameof(ToneMappingDescription));
        public static string ToneAutomaticName => Get(nameof(ToneAutomaticName));
        public static string ToneMappingName => Get(nameof(ToneMappingName));
        public static string ToneInputPeakName => Get(nameof(ToneInputPeakName));
        public static string ToneInputPeakDescription => Get(nameof(ToneInputPeakDescription));
        public static string ToneOutputPeakName => Get(nameof(ToneOutputPeakName));
        public static string ToneOutputPeakDescription => Get(nameof(ToneOutputPeakDescription));
        public static string ToneKneeName => Get(nameof(ToneKneeName));
        public static string ToneKneeDescription => Get(nameof(ToneKneeDescription));
        public static string ToneScaleName => Get(nameof(ToneScaleName));
        public static string ToneScaleDescription => Get(nameof(ToneScaleDescription));
        public static string ToneChannelMixName => Get(nameof(ToneChannelMixName));
        public static string ToneChannelMixDescription => Get(nameof(ToneChannelMixDescription));
        public static string ToneInvalidValues => Get(nameof(ToneInvalidValues));
        public static string RgbClipInvalidPeak => Get(nameof(RgbClipInvalidPeak));
        public static string ClippingLuminanceName => Get(nameof(ClippingLuminanceName));
        public static string ToneUnrepresentable => Get(nameof(ToneUnrepresentable));
        public static string TonePreviewContinues => Get(nameof(TonePreviewContinues));
        public static string ToneSettingsRejected => Get(nameof(ToneSettingsRejected));
        public static string UseInputContextDescription => Get(nameof(UseInputContextDescription));
        public static string UseInputContextName => Get(nameof(UseInputContextName));
        public static string UseTimelineSettingsDescription => Get(nameof(UseTimelineSettingsDescription));
        public static string UseTimelineSettingsName => Get(nameof(UseTimelineSettingsName));
        public static string HlgGammaModeName => Get(nameof(HlgGammaModeName));
        public static string ProcessingReferenceNitsName => Get(nameof(ProcessingReferenceNitsName));
        public static string AutomaticValue => Get(nameof(AutomaticValue));
        public static string InheritedValue => Get(nameof(InheritedValue));
        public static string InputPeakUnavailableValue => Get(nameof(InputPeakUnavailableValue));
        public static string OutputTargetName => Get(nameof(OutputTargetName));
        public static string OutputToProject => Get(nameof(OutputToProject));
        public static string OutputToTimeline => Get(nameof(OutputToTimeline));
        public static string OutputExplicit => Get(nameof(OutputExplicit));
    }
}
