using YMM4ColorManagementPlugin.Preview.ColorManagement.Localization;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.Settings;

namespace YMM4ColorManagementPlugin.Preview.Settings
{
    // 編集画面は編集中・保存済みの値と表示文言を扱う。機能の起動やフックの設定は起動側が担当する。
    internal sealed class PreviewFeatureSettingsViewModel : Bindable
    {
        private readonly PreviewFeatureSettingsService store;
        private readonly Func<WindowsPreviewFeatureState> readState;
        private PreviewFeaturePreferences saved = new(), edited = new();
        private WindowsPreviewFeatureState state;
        private long generation;

        internal PreviewFeatureSettingsViewModel(PreviewFeatureSettingsService store,
            Func<WindowsPreviewFeatureState> readState, PreviewFeaturePreferences? applied)
        {
            this.store = store;
            this.readState = readState;
            state = readState();
            var initial = store.Snapshot;
            saved = edited = initial.Preferences;
            generation = initial.Revision;
        }

        internal WindowsPreviewFeatureState State => state;
        internal PreviewFeatureSettingsService Store => store;
        internal PreviewFeaturePreferences Draft => edited;
        internal bool HasChanges => edited != saved;
        public bool ColorDisplayEnabled
        {
            get => edited.ColorDisplayEnabled;
            set
            {
                if (value != edited.ColorDisplayEnabled)
                {
                    edited = edited with
                    {
                        ColorDisplayEnabled = value
                    };
                    OnPropertyChanged();
                }
            }
        }
        public string RestartMessage => state.Behavior == PreviewEffectiveBehavior.RestartRequired
            ? ColorManagedPreviewResources.PreviewOwnerRestartRequired
            : state.ColorReason == "color-next-start-required" ? ColorManagedPreviewResources.PreviewOwnerStartupRestart
            : saved.ColorDisplayEnabled && !state.ColorAvailable ? ColorStatus
            : string.Empty;
        // 警告は確定した設定と実際に利用できる機能に合わせる。編集中の切り替えは適用後に反映する。
        internal string ColorWarning => saved.ColorDisplayEnabled && !state.ColorAvailable
            ? ColorStatus : string.Empty;
        public string ColorStatus => state.ColorAvailable ? ColorManagedPreviewResources.PreviewFeatureAvailable
            : Reason(state.ColorReason);
        private static string Reason(string reason) => reason == "disabled-in-settings"
            ? string.Empty
            : reason.StartsWith("feature-settings-invalid:", StringComparison.Ordinal) ? ColorManagedPreviewResources.PreviewFeatureInvalidSettings
            : reason == "color-next-start-required" ? ColorManagedPreviewResources.PreviewOwnerStartupRestart
            : reason == "color-current-display-unconfirmed" ? string.Empty
            : ColorManagedPreviewResources.PreviewFeatureColorUnavailable;

        internal bool Save()
        {
            if (!store.TryUpdate(edited, generation, out _))
            {
                return false;
            }

            var value = store.Snapshot;
            Accept(value.Preferences, value.Revision);
            return true;
        }
        internal void Accept(PreviewFeaturePreferences value, long revision)
        {
            saved = edited = value;
            generation = revision;
            ChangedAll();
        }
        internal void Discard()
        {
            edited = saved;
            ChangedAll();
        }
        internal void Refresh()
        {
            state = readState();
            ChangedAll();
        }
        private void ChangedAll() => OnPropertyChanged(null!);
    }
}
