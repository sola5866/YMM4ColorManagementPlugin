using Newtonsoft.Json;
using System.Diagnostics;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Settings;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Localization;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement
{
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class PreviewSettings : SettingsBase<PreviewSettings>
    {
        private PreviewCommittedSettings committed = PreviewCommittedSettings.Default;
        private readonly AsyncLocal<PreviewCommittedSettings?> saving = new();
        private PreviewCommittedSettings SavedSnapshot => saving.Value ?? Volatile.Read(ref committed);
        [JsonIgnore]
        internal PreviewSettingsService Service
        {
            get;
        }
        public PreviewSettings()
        {
            Service = new(adopt: value => Volatile.Write(ref committed, value), save: Save);
        }
        [JsonProperty("PreviewToneMappingSettings")]
        private PreviewToneMappingPreferences? ToneMappingSettings
        {
            get => SavedSnapshot.Tone; set => committed = committed with { Tone = value! };
        }
        [JsonProperty("PreviewFeatures")]
        private PreviewFeaturePreferences? Features
        {
            get => SavedSnapshot.Features; set => committed = committed with { Features = value! };
        }
        [JsonIgnore] public override SettingsCategory Category => SettingsCategory.Tool;
        [JsonIgnore] public override string Name => ColorManagedPreviewResources.SettingsPageName;
        [JsonIgnore] public override bool HasSettingView => true;
        [JsonIgnore]
        public override object SettingView => new PreviewSettingsView
        {
            DataContext = new PreviewSettingsViewModel(Service, features: new PreviewFeatureSettingsViewModel(
                Service.Features, WindowsPreviewFeatureState.Read, Service.Snapshot.Features)),
        };

        // ファイル入出力は SettingsBase に任せ、シリアライザーへ渡すメモリ上の値を固定する。
        // SDK からの更新が並行しても、保存した項目が異なる世代から混ざるのを防ぐ。
        public override void Save()
        {
            var previous = saving.Value;
            try
            {
                base.Save();
            }
            finally { saving.Value = previous; }
        }

        [System.Runtime.Serialization.OnSerializing]
        private void CaptureSavedValues(System.Runtime.Serialization.StreamingContext _)
            => saving.Value = Volatile.Read(ref committed);
        [System.Runtime.Serialization.OnSerialized]
        private void ReleaseSavedValues(System.Runtime.Serialization.StreamingContext _)
            => saving.Value = null;

        public override void Initialize()
        {
            if (!PreviewToneMappingState.TryValidate(committed.Tone, out var tone) || committed.Features is null)
            {
                committed = PreviewCommittedSettings.Default;
                try
                {
                    Log.Default.Write("Preview settings contain invalid values; all three preferences were reset to defaults.", new System.IO.InvalidDataException("invalid-preview-settings"));
                }
                catch (Exception logFailure) { Debug.WriteLine(logFailure); } // 診断ログが書けない場合も既定値への復旧を続ける。
            }
            else
            {
                committed = committed with
                {
                    Tone = tone,
                    Generation = 0
                };
            }

            Service.Initialize(committed);
        }
    }
}
