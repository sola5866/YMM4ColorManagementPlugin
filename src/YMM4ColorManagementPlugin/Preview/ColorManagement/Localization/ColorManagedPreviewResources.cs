// プレビューの設定画面と状態表示が使う文言を、現在の UI カルチャーのリソースから読み出す。
using System.Globalization;
using System.Resources;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Localization
{
    public static class ColorManagedPreviewResources
    {
        private static readonly ResourceManager Manager = new(
            "YMM4ColorManagementPlugin.Preview.ColorManagement.Localization.ColorManagedPreviewResources",
            typeof(ColorManagedPreviewResources).Assembly);
        public static CultureInfo? Culture
        {
            get; set;
        }
        private static string Get(string name)
        {
            var culture = Culture ?? CultureInfo.CurrentUICulture;
            if (culture.Name == "ja")
            {
                culture = CultureInfo.GetCultureInfo("ja-JP");
            }

            return Manager.GetString(name, culture) ?? name;
        }
        public static string PreviewToneMappingMethodLabel => Get(nameof(PreviewToneMappingMethodLabel));
        public static string PreviewImageGenerationFailed => Get(nameof(PreviewImageGenerationFailed));
        public static string PluginName => Get(nameof(PluginName));
        public static string SettingsPageName => Get(nameof(SettingsPageName));
        public static string PreviewOwnerUnavailable => Get(nameof(PreviewOwnerUnavailable));
        public static string PreviewOwnerRestoring => Get(nameof(PreviewOwnerRestoring));
        public static string PreviewOwnerRestartRequired => Get(nameof(PreviewOwnerRestartRequired));
        public static string PreviewOwnerStartupRestart => Get(nameof(PreviewOwnerStartupRestart));
        public static string PreviewToneMappingAlgorithmLabel => Get(nameof(PreviewToneMappingAlgorithmLabel));
        public static string PreviewToneMappingOff => Get(nameof(PreviewToneMappingOff));
        public static string PreviewToneMappingAlgorithmEquivalentWhiteRgbScale => Get(nameof(PreviewToneMappingAlgorithmEquivalentWhiteRgbScale));
        public static string PreviewToneMappingAlgorithmLuminanceIctcpCompression => Get(nameof(PreviewToneMappingAlgorithmLuminanceIctcpCompression));
        public static string PreviewToneMappingAlgorithmBt2020RgbClip => Get(nameof(PreviewToneMappingAlgorithmBt2020RgbClip));
        public static string PreviewToneMappingAlgorithmHlgReferenceDisplayAdaptation => Get(nameof(PreviewToneMappingAlgorithmHlgReferenceDisplayAdaptation));
        public static string PreviewToneMappingManualPeakLabel => Get(nameof(PreviewToneMappingManualPeakLabel));
        public static string PreviewToneMappingManualPeakValidation => Get(nameof(PreviewToneMappingManualPeakValidation));
        public static string PreviewToneMappingHlgManualPeakValidation => Get(nameof(PreviewToneMappingHlgManualPeakValidation));
        public static string PreviewToneMappingStatusNotObserved => Get(nameof(PreviewToneMappingStatusNotObserved));
        public static string PreviewToneMappingStatusDisplayUnavailable => Get(nameof(PreviewToneMappingStatusDisplayUnavailable));
        public static string PreviewToneMappingStatusDeliveryUnavailable => Get(nameof(PreviewToneMappingStatusDeliveryUnavailable));
        public static string PreviewToneMappingStatusCanonicalUnavailable => Get(nameof(PreviewToneMappingStatusCanonicalUnavailable));
        public static string PreviewToneMappingStatusColorVolumeUnavailable => Get(nameof(PreviewToneMappingStatusColorVolumeUnavailable));
        public static string PreviewToneMappingStatusColorVolumeInvalid => Get(nameof(PreviewToneMappingStatusColorVolumeInvalid));
        public static string PreviewToneMappingStatusWhiteUnavailable => Get(nameof(PreviewToneMappingStatusWhiteUnavailable));
        public static string PreviewToneMappingStatusParametersInvalid => Get(nameof(PreviewToneMappingStatusParametersInvalid));
        public static string PreviewToneMappingStatusUnavailable => Get(nameof(PreviewToneMappingStatusUnavailable));
        public static string SaveFailedMessage => Get(nameof(SaveFailedMessage));
        public static string SettingsConflict => Get(nameof(SettingsConflict));
        public static string DiscardChangesButton => Get(nameof(DiscardChangesButton));
        public static string ApplyButton => Get(nameof(ApplyButton));
        public static string PreviewColorDisplayLabel => Get(nameof(PreviewColorDisplayLabel));
        public static string PreviewFeatureAvailable => Get(nameof(PreviewFeatureAvailable));
        public static string PreviewFeatureColorUnavailable => Get(nameof(PreviewFeatureColorUnavailable));
        public static string PreviewFeatureInvalidSettings => Get(nameof(PreviewFeatureInvalidSettings));
        public static string PreviewFeaturesTitle => Get(nameof(PreviewFeaturesTitle));
        public static string PreviewFeatureUnconfirmed => Get(nameof(PreviewFeatureUnconfirmed));
    }
}
