using System.Globalization;
using System.Resources;

namespace YMM4ColorManagementPlugin.Integration.Localization
{
    public static class IntegrationResources
    {
        private static readonly ResourceManager Manager = new(
            "YMM4ColorManagementPlugin.Integration.Localization.IntegrationResources",
            typeof(IntegrationResources).Assembly);

        internal static string ProjectSavedColorSpace => Get(nameof(ProjectSavedColorSpace));
        internal static string SceneFieldInvalid => Get(nameof(SceneFieldInvalid));
        public static string WriterFinalizing => Get(nameof(WriterFinalizing));
        public static string WriterCancelled => Get(nameof(WriterCancelled));
        public static string WriterFailed => Get(nameof(WriterFailed));
        public static CultureInfo? Culture
        {
            get; set;
        }

        private static string Get(string name)
        {
            var culture = Culture ?? CultureInfo.CurrentUICulture;
            // ja の要求から ja-JP のサテライトへは自動で切り替わらないため、ここで明示的に選ぶ。
            if (culture.Name == "ja")
            {
                culture = CultureInfo.GetCultureInfo("ja-JP");
            }

            return Manager.GetString(name, culture) ?? name;
        }

        public static string PluginName => Get(nameof(PluginName));
        public static string HostConnectionUnavailable => Get(nameof(HostConnectionUnavailable));
        public static string HostConnectionCleanupFailed => Get(nameof(HostConnectionCleanupFailed));
        public static string SettingsRestartNotice => Get(nameof(SettingsRestartNotice));
        public static string BasicGroupHeader => Get(nameof(BasicGroupHeader));
        public static string OperationModeLabel => Get(nameof(OperationModeLabel));
        public static string ModeDisabled => Get(nameof(ModeDisabled));
        public static string ModeSdrCompatible => Get(nameof(ModeSdrCompatible));
        public static string ModeHdrManaged => Get(nameof(ModeHdrManaged));
        public static string PluginColorPolicyHeader => Get(nameof(PluginColorPolicyHeader));
        public static string NewProjectDefaultsHeader => Get(nameof(NewProjectDefaultsHeader));
        public static string ExistingProjectsNotice => Get(nameof(ExistingProjectsNotice));
        public static string ParticipationModeLabel => Get(nameof(ParticipationModeLabel));
        public static string ParticipationLegacy => Get(nameof(ParticipationLegacy));
        public static string ParticipationManaged => Get(nameof(ParticipationManaged));
        public static string ParticipationModeToolTip => Get(nameof(ParticipationModeToolTip));
        public static string ColorGamutLabel => Get(nameof(ColorGamutLabel));
        public static string ColorTransferLabel => Get(nameof(ColorTransferLabel));
        public static string OutputColorSpaceLabel => Get(nameof(OutputColorSpaceLabel));
        public static string InputFallbackLabel => Get(nameof(InputFallbackLabel));
        public static string InputFallbackToolTip => Get(nameof(InputFallbackToolTip));
        public static string SdrReferenceWhiteLabel => Get(nameof(SdrReferenceWhiteLabel));
        public static string HdrPeakWhiteLabel => Get(nameof(HdrPeakWhiteLabel));
        public static string ExternalProviderHeader => Get(nameof(ExternalProviderHeader));
        public static string ExternalProviderDescription => Get(nameof(ExternalProviderDescription));
        public static string ProviderTypeHeader => Get(nameof(ProviderTypeHeader));
        public static string EncodingHeader => Get(nameof(EncodingHeader));
        public static string AddButton => Get(nameof(AddButton));
        public static string DeleteButton => Get(nameof(DeleteButton));
        public static string DiscardChangesButton => Get(nameof(DiscardChangesButton));
        public static string ApplyButton => Get(nameof(ApplyButton));
        public static string SavedRestartStatus => Get(nameof(SavedRestartStatus));
        public static string SaveFailedMessage => Get(nameof(SaveFailedMessage));
        public static string DiscardedStatus => Get(nameof(DiscardedStatus));
        public static string SdrWhiteValidationMessage => Get(nameof(SdrWhiteValidationMessage));
        public static string HdrPeakValidationMessage => Get(nameof(HdrPeakValidationMessage));
        public static string ColorSpaceLabel => Get(nameof(ColorSpaceLabel));
        public static string ProjectSdrReferenceWhiteToolTip => Get(nameof(ProjectSdrReferenceWhiteToolTip));
        public static string ProjectHdrPeakWhiteToolTip => Get(nameof(ProjectHdrPeakWhiteToolTip));
        public static string BackgroundColorSpaceLabel => Get(nameof(BackgroundColorSpaceLabel));
        public static string BackgroundSrgb => Get(nameof(BackgroundSrgb));
        public static string BackgroundBt709 => Get(nameof(BackgroundBt709));
        public static string BackgroundBt2020 => Get(nameof(BackgroundBt2020));
        public static string ProjectOutputValidationMessage => Get(nameof(ProjectOutputValidationMessage));
        public static string OkLabel => Get(nameof(OkLabel));
        public static string CancelLabel => Get(nameof(CancelLabel));
        public static string InitialColorContextEffectName => Get(nameof(InitialColorContextEffectName));
        public static string InputProfileDescription => Get(nameof(InputProfileDescription));
        public static string MappingNone => Get(nameof(MappingNone));
        public static string ClipToOutputPeak => Get(nameof(ClipToOutputPeak));
        public static string ClipToOutputGamut => Get(nameof(ClipToOutputGamut));
        public static string ColorSpaceTransformEffectName => Get(nameof(ColorSpaceTransformEffectName));
        public static string UseInputContextName => Get(nameof(UseInputContextName));
        public static string UseInputContextDescription => Get(nameof(UseInputContextDescription));
        public static string InputGamutName => Get(nameof(InputGamutName));
        public static string InputGamutDescription => Get(nameof(InputGamutDescription));
        public static string InputTransferName => Get(nameof(InputTransferName));
        public static string InputTransferDescription => Get(nameof(InputTransferDescription));
        public static string InputGammaName => Get(nameof(InputGammaName));
        public static string InputGammaDescription => Get(nameof(InputGammaDescription));
        public static string UseTimelineSettingsName => Get(nameof(UseTimelineSettingsName));
        public static string UseTimelineSettingsDescription => Get(nameof(UseTimelineSettingsDescription));
        public static string OutputGamutName => Get(nameof(OutputGamutName));
        public static string OutputGamutDescription => Get(nameof(OutputGamutDescription));
        public static string OutputTransferName => Get(nameof(OutputTransferName));
        public static string OutputTransferDescription => Get(nameof(OutputTransferDescription));
        public static string OutputGammaName => Get(nameof(OutputGammaName));
        public static string OutputGammaDescription => Get(nameof(OutputGammaDescription));
        public static string EnableToneMappingName => Get(nameof(EnableToneMappingName));
        public static string EnableToneMappingDescription => Get(nameof(EnableToneMappingDescription));
        public static string ToneMappingName => Get(nameof(ToneMappingName));
        public static string ToneMappingDescription => Get(nameof(ToneMappingDescription));
        public static string EnableGamutMappingName => Get(nameof(EnableGamutMappingName));
        public static string EnableGamutMappingDescription => Get(nameof(EnableGamutMappingDescription));
        public static string GamutMappingName => Get(nameof(GamutMappingName));
        public static string GamutMappingDescription => Get(nameof(GamutMappingDescription));
        public static string InputPeakName => Get(nameof(InputPeakName));
        public static string InputPeakDescription => Get(nameof(InputPeakDescription));
        public static string OutputPeakName => Get(nameof(OutputPeakName));
        public static string OutputPeakDescription => Get(nameof(OutputPeakDescription));
        public static string MaterialIccOrigin => Get(nameof(MaterialIccOrigin));
        public static string UpstreamOrigin => Get(nameof(UpstreamOrigin));
        public static string TimelineOrigin => Get(nameof(TimelineOrigin));
        public static string MaterialInputOrigin => Get(nameof(MaterialInputOrigin));
        public static string PreviousOutputOrigin => Get(nameof(PreviousOutputOrigin));
        public static string UpstreamContextOrigin => Get(nameof(UpstreamContextOrigin));
        public static string InputContextOrigin => Get(nameof(InputContextOrigin));
        public static string Unresolved => Get(nameof(Unresolved));
        public static string DefaultSelection => Get(nameof(DefaultSelection));
        public static string PresetNotLoadedFormat => Get(nameof(PresetNotLoadedFormat));
        public static string NotFoundFormat => Get(nameof(NotFoundFormat));
        public static string UnavailableReasonFormat => Get(nameof(UnavailableReasonFormat));
        public static string GammaRangeToolTip => Get(nameof(GammaRangeToolTip));
        public static string IccOverrideUnavailableToolTip => Get(nameof(IccOverrideUnavailableToolTip));
        public static string SettingsPageName => Get(nameof(SettingsPageName));
        public static string ProjectOutputApplyFailed => Get(nameof(ProjectOutputApplyFailed));
        public static string ProjectColorSettingsToolName => Get(nameof(ProjectColorSettingsToolName));
        public static string ProjectOutputOpenProject => Get(nameof(ProjectOutputOpenProject));
        public static string SceneSettingsTitle => Get(nameof(SceneSettingsTitle));
        public static string SceneActive => Get(nameof(SceneActive));
        public static string SceneOverride => Get(nameof(SceneOverride));
        public static string SceneSettingsHelp => Get(nameof(SceneSettingsHelp));
        public static string ScenePendingChanges => Get(nameof(ScenePendingChanges));
        public static string SceneGamma => Get(nameof(SceneGamma));
        public static string SceneParameterDefault => Get(nameof(SceneParameterDefault));
        public static string SceneSdrWhiteHelp => Get(nameof(SceneSdrWhiteHelp));
        public static string SceneHdrPeakHelp => Get(nameof(SceneHdrPeakHelp));
        public static string ProjectOutputUnavailable => Get(nameof(ProjectOutputUnavailable));
        public static string ProjectOutputChanged => Get(nameof(ProjectOutputChanged));
        internal static string ProjectOutputSceneRemoved => Get(nameof(ProjectOutputSceneRemoved));
        public static string ProjectTimelineSection => Get(nameof(ProjectTimelineSection));
        public static string ProjectToneMappingPeakLabel => Get(nameof(ProjectToneMappingPeakLabel));
        internal static string ProjectHdrTargetPeakHelp => Get(nameof(ProjectHdrTargetPeakHelp));
        public static string ProjectTimelineColorSpaceLabel => Get(nameof(ProjectTimelineColorSpaceLabel));
        public static string ProjectTimelineReferenceKindLabel => Get(nameof(ProjectTimelineReferenceKindLabel));
        public static string ProjectTimelineDisplayReference => Get(nameof(ProjectTimelineDisplayReference));
        public static string ProjectTimelineSceneReference => Get(nameof(ProjectTimelineSceneReference));
        public static string ProjectTimelineWhiteLabel => Get(nameof(ProjectTimelineWhiteLabel));
        public static string ProjectTimelinePeakLabel => Get(nameof(ProjectTimelinePeakLabel));
        public static string ProjectTimelineSceneUnitLabel => Get(nameof(ProjectTimelineSceneUnitLabel));
        public static string ProjectTimelineHlgPeakLabel => Get(nameof(ProjectTimelineHlgPeakLabel));
        public static string ProjectTimelineHlgGammaLabel => Get(nameof(ProjectTimelineHlgGammaLabel));
        public static string ProjectTimelineUseDefinition => Get(nameof(ProjectTimelineUseDefinition));
        public static string ProjectTimelineLocalDefinitionFormat => Get(nameof(ProjectTimelineLocalDefinitionFormat));
        public static string ProjectTimelineExplanation => Get(nameof(ProjectTimelineExplanation));
        public static string ProjectRgbDeliveryExplanation => Get(nameof(ProjectRgbDeliveryExplanation));
        public static string ProjectEditingSection => Get(nameof(ProjectEditingSection));
        public static string ProjectPlacementSection => Get(nameof(ProjectPlacementSection));
        public static string ProjectOutputSection => Get(nameof(ProjectOutputSection));
        public static string ProjectPlacementWhiteLabel => Get(nameof(ProjectPlacementWhiteLabel));
        public static string ProjectTimelineModeLabel => Get(nameof(ProjectTimelineModeLabel));
        public static string ProjectFollowTimeline => Get(nameof(ProjectFollowTimeline));
        public static string ProjectColorSpaceBt709Gamma24 => Get(nameof(ProjectColorSpaceBt709Gamma24));
        public static string ProjectColorSpaceBt2020Gamma24 => Get(nameof(ProjectColorSpaceBt2020Gamma24));
        public static string ProjectColorSpaceBt709Oetf => Get(nameof(ProjectColorSpaceBt709Oetf));
        public static string ProjectColorSpaceBt2020Oetf => Get(nameof(ProjectColorSpaceBt2020Oetf));
        public static string ProjectColorSpaceHlg => Get(nameof(ProjectColorSpaceHlg));
        public static string ProjectColorSpacePq => Get(nameof(ProjectColorSpacePq));
        public static string ProjectColorSpaceLinear => Get(nameof(ProjectColorSpaceLinear));
        public static string ProjectFollowOutput => Get(nameof(ProjectFollowOutput));
        public static string ProjectSpecifyTimeline => Get(nameof(ProjectSpecifyTimeline));
        public static string ProjectTimelineDetails => Get(nameof(ProjectTimelineDetails));
    }
}
