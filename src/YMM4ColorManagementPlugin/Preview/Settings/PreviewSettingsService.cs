using System.Diagnostics;
using YukkuriMovieMaker.Commons;
#if !UNIFIED_PREVIEW
using YMM4ColorManagementPlugin.PluginApi.Preview;
#endif

namespace YMM4ColorManagementPlugin.Preview.Settings
{
    internal sealed record PreviewCommittedSettings(PreviewToneMappingPreferences Tone, PreviewFeaturePreferences Features, long Generation = 0)
    {
        internal static PreviewCommittedSettings Default => new(new(), new());
#if !UNIFIED_PREVIEW
        internal PreviewToneMappingSnapshot ToneSnapshot => new(new(Tone.Method, Tone.DisplayPeakLuminanceNits), Generation);
#endif
        internal PreviewFeatureSnapshot FeatureSnapshot => new(Features, Generation);
    }

    // 設定ページの確定値と改訂番号を一つにまとめ、通知と保存をキューで順序付ける。
    internal sealed class PreviewSettingsService
#if !UNIFIED_PREVIEW
        : IPreviewSettingsService
#endif
    {
#if !INTEGRATION_PREVIEW
        internal static PreviewSettingsService Current => ColorManagement.PreviewSettings.Default.Service;
#endif
        private readonly object gate = new();
        private readonly Action<PreviewCommittedSettings> adopt;
        private readonly Action save;
        private PreviewCommittedSettings current;
        private readonly Queue<(Action<long>[] Tone, Action<PreviewFeatureSnapshot>[] Features, PreviewCommittedSettings State)> notifications = new();
        private bool notifying;
        internal event Action<long>? Changed;
        internal event Action<PreviewFeatureSnapshot>? FeaturesChanged;
        internal PreviewFeatureSettingsService Features
        {
            get;
        }
        internal PreviewCommittedSettings Snapshot
        {
            get
            {
                lock (gate)
                {
                    return current;
                }
            }
        }

        internal PreviewSettingsService(PreviewToneMappingPreferences? tone = null, PreviewFeaturePreferences? features = null,
            Action<PreviewCommittedSettings>? adopt = null, Action? save = null)
        {
            current = new(tone ?? new(), features ?? new());
            this.adopt = adopt ?? (_ => { });
            this.save = save ?? (() => { });
            Features = new(this);
        }
        // デシリアライズの復旧は設定ページが担当する。初期化では通知や保存をせず、確定値のみを準備する。
        internal void Initialize(PreviewCommittedSettings value)
        {
            lock (gate)
            {
                current = value with
                {
                    Generation = 0
                };
            }
        }

#if !UNIFIED_PREVIEW
        public PreviewToneMappingSnapshot GetToneMapping() => Snapshot.ToneSnapshot;

        public bool TryUpdateToneMapping(PreviewToneMappingSettings settings, long expectedGeneration, out string reason)
        {
            ArgumentNullException.ThrowIfNull(settings);
#if INTEGRATION_PREVIEW
            if (remoteWrite is { } write)
            {
                var result = write(settings.Method, settings.DisplayPeakLuminanceNits, expectedGeneration);
                reason = result.Reason;
                return result.Accepted;
            }
#endif
            return TryWriteTone(settings.Method, settings.DisplayPeakLuminanceNits, expectedGeneration, out reason);
        }
#endif

        internal bool TryWriteTone(string method, double peak, long expectedGeneration, out string reason)
        {
            bool accepted;
            lock (gate)
            {
                accepted = CommitLocked(new(method, peak), current.Features, expectedGeneration, out _, out reason);
            }

            if (accepted)
            {
                DrainNotifications();
            }

            return accepted;
        }

#if INTEGRATION_PREVIEW
        private PreviewDisplayToneWrite? remoteWrite;

        internal void ConnectToneWriter(PreviewDisplayToneWrite write) => remoteWrite = write;

        internal void ObserveRemoteSettings(string method, double peak, bool enabled, long generation)
        {
            Action<long>? tone;
            Action<PreviewFeatureSnapshot>? features;
            PreviewCommittedSettings snapshot;
            lock (gate)
            {
                if (generation < current.Generation)
                {
                    return;
                }

                snapshot = new(new(method, peak), new(enabled), generation);
                if (current == snapshot)
                {
                    return;
                }

                current = snapshot;
                tone = Changed;
                features = FeaturesChanged;
            }
            tone?.Invoke(generation);
            features?.Invoke(snapshot.FeatureSnapshot);
        }
#endif

        internal bool TryUpdateFeatures(PreviewFeaturePreferences preferences, long expectedGeneration, out string reason)
        {
            bool accepted;
            lock (gate)
            {
                accepted = CommitLocked(current.Tone, preferences, expectedGeneration, out _, out reason);
            }

            if (accepted)
            {
                DrainNotifications();
            }

            return accepted;
        }

        internal bool Commit(PreviewToneMappingPreferences tone, PreviewFeaturePreferences features, long expectedGeneration,
            out PreviewCommittedSettings snapshot, out string reason)
        {
            bool accepted;
            lock (gate)
            {
                accepted = CommitLocked(tone, features, expectedGeneration, out snapshot, out reason);
            }

            if (accepted)
            {
                DrainNotifications();
            }

            return accepted;
        }

        private bool CommitLocked(PreviewToneMappingPreferences tone, PreviewFeaturePreferences features, long expectedGeneration,
            out PreviewCommittedSettings snapshot, out string reason)
        {
            snapshot = current;
            if (!PreviewToneMappingState.TryValidate(tone, out var normalized) || features is null)
            {
                reason = "invalid-preview-settings";
                return false;
            }
            if (expectedGeneration != current.Generation)
            {
                reason = "stale-settings-generation";
                return false;
            }
            var changed = current.Tone != normalized || current.Features != features;
            snapshot = changed ? new(normalized, features, checked(current.Generation + 1)) : current;
            var toneListeners = changed ? Changed?.GetInvocationList().Cast<Action<long>>().ToArray() ?? [] : [];
            var featureListeners = changed ? FeaturesChanged?.GetInvocationList().Cast<Action<PreviewFeatureSnapshot>>().ToArray() ?? [] : [];
            notifications.EnsureCapacity(checked(notifications.Count + 1));
            // 通知とファイル入出力の前に、ページのフィールドと実行時の設定を同じ確定値へ更新する。
            adopt(snapshot);
            current = snapshot;
            notifications.Enqueue((toneListeners, featureListeners, snapshot));
            reason = changed ? "applied" : "unchanged";
            return true;
        }

        private void DrainNotifications()
        {
            lock (gate)
            {
                if (notifying)
                {
                    return;
                }

                notifying = true;
            }
            while (true)
            {
                (Action<long>[] Tone, Action<PreviewFeatureSnapshot>[] Features, PreviewCommittedSettings State) next;
                lock (gate)
                {
                    if (!notifications.TryDequeue(out next))
                    {
                        notifying = false;
                        return;
                    }
                }

                foreach (var listener in next.Tone)
                {
                    try
                    {
                        listener(next.State.Generation);
                    }
                    catch (Exception error) { Trace.TraceError(error.ToString()); }
                }

                var features = new PreviewFeatureSnapshot(next.State.Features, next.State.Generation);
                foreach (var listener in next.Features)
                {
                    try
                    {
                        listener(features);
                    }
                    catch (Exception error) { Trace.TraceError(error.ToString()); }
                }
                // SettingsBase にファイル入出力を任せる。保存が失敗しても確定済みの実行時設定を維持する。
                try
                {
                    save();
                }
                catch (Exception error) { Log.Default.Write("Preview standard settings could not be saved.", error); }
            }
        }
    }
}
