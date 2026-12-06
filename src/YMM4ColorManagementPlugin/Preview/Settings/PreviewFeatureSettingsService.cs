using Newtonsoft.Json;

namespace YMM4ColorManagementPlugin.Preview.Settings
{
    [JsonObject(MemberSerialization.OptIn)]
    internal sealed record PreviewFeaturePreferences
    {
        public PreviewFeaturePreferences()
        {
        }
        internal PreviewFeaturePreferences(bool colorDisplayEnabled)
        {
            ColorDisplayEnabled = colorDisplayEnabled;
        }
        [JsonProperty] public bool ColorDisplayEnabled { get; init; } = true;
    }
    internal sealed record PreviewFeatureSnapshot(PreviewFeaturePreferences Preferences, long Revision);

    // 再生側は設定ページが確定したスナップショットを参照する。別の設定ファイルを読み直す必要はない。
    internal sealed class PreviewFeatureSettingsService(PreviewSettingsService owner)
    {
#if !INTEGRATION_PREVIEW
        internal static PreviewFeatureSettingsService Current => PreviewSettingsService.Current.Features;
#endif
        internal PreviewSettingsService Owner => owner;
        internal event Action<PreviewFeatureSnapshot> Changed
        {
            add => owner.FeaturesChanged += value; remove => owner.FeaturesChanged -= value;
        }
        internal PreviewFeatureSnapshot Snapshot => owner.Snapshot.FeatureSnapshot;
        internal PreviewFeaturePreferences Read() => Snapshot.Preferences;
        internal bool TryUpdate(PreviewFeaturePreferences preferences, long expectedGeneration, out string reason)
            => owner.TryUpdateFeatures(preferences, expectedGeneration, out reason);
    }
}
