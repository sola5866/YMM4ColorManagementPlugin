using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter;
using YMM4ColorManagementPlugin.Preview.Presentation;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.Preview.Settings;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.DisplayState;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery
{
    /// <summary>
    /// 機能が有効な間、必要に応じて再描画を通知します。ウィンドウ登録と表示の観測は観測サービスが担当し、
    /// 観測結果の経路識別子を比較して通知が必要かをここで判断します。
    /// </summary>
    internal sealed class WindowsDisplayNotificationService : IDisposable
    {
        private readonly IPreviewRefreshSource refreshSource;
        private readonly WindowsDisplayObservationService observations;
        private readonly PreviewSettingsService settings;
        private readonly PreviewFeatureSettingsService features;
        private readonly ManagedPresentationRefreshSelect selectRefresh;
        private readonly ConditionalWeakTable<WindowsDisplayObservationService.WindowState, ComparisonState> comparisons = new();
        private long changeSequence;
        private int active = 1;

        internal WindowsDisplayNotificationService(
            IPreviewRefreshSource refreshSource,
            IWindowsDisplaySnapshotProvider snapshots,
            bool startPolling = true,
            PreviewSettingsService? settings = null, PreviewFeatureSettingsService? features = null)
        {
            this.refreshSource = refreshSource
                ?? throw new ArgumentNullException(nameof(refreshSource));
#if INTEGRATION_PREVIEW
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.features = features ?? this.settings.Features;
#else
            this.settings = settings ?? PreviewSettingsService.Current;
            this.features = features ?? PreviewFeatureSettingsService.Current;
#endif
            selectRefresh = (snapshots as PreviewDisplayObservations)?.SelectRefresh ?? ManagedPresentationRefresh.Select;
            this.settings.Changed += OnSettingsChanged;
            this.features.Changed += OnFeaturesChanged;
            // ネイティブ通知や定期照会を始める前に、2 種類の通知の受信先を登録する。
            try
            {
                observations = new WindowsDisplayObservationService(
                    snapshots, OnObserved, Publish, startPolling);
            }
            catch { this.settings.Changed -= OnSettingsChanged; this.features.Changed -= OnFeaturesChanged; throw; }
        }

        private void OnSettingsChanged(long revision) => Publish(PreviewRefreshReason.ParticipantSettingsChanged);
        private void OnFeaturesChanged(PreviewFeatureSnapshot state) => Publish(PreviewRefreshReason.ParticipantSettingsChanged);

        internal IDisposable RegisterWindow(IntPtr hwnd) => observations.RegisterWindow(hwnd);

        private void OnObserved(
            WindowsDisplayObservationService.WindowState registration,
            WindowsDisplayObservation observation)
        {
            if (Volatile.Read(ref active) == 0)
            {
                return;
            }

            var decision = PreviewDisplayRoutePlanner.Resolve(observation);
            var comparison = comparisons.GetValue(registration, static _ => new ComparisonState());
            PreviewDisplayRouteDecision? previous;
            long previousRevision;
            lock (comparison)
            {
                if (Volatile.Read(ref active) == 0)
                {
                    return;
                }

                previous = comparison.LastDecision;
                previousRevision = comparison.InvalidationRevision;
                comparison.InvalidationRevision = observation.InvalidationRevision;
                comparison.LastDecision = decision;
            }
            var refresh = selectRefresh(previous is null ? null :
                (previous.Generation, previous.TargetIdentity, previous.Parameters.MonitorProfileGeneration, previousRevision),
                (decision.Generation, decision.TargetIdentity, decision.Parameters.MonitorProfileGeneration, observation.InvalidationRevision));
            if (refresh is null)
            {
                return;
            }

            Publish(refresh switch
            {
                "monitor-profile" => PreviewRefreshReason.MonitorColorProfileChanged,
                "monitor-association" => PreviewRefreshReason.MonitorAssociationChanged,
                "display-state" => PreviewRefreshReason.ExternalDisplayStateChanged,
                _ => throw new InvalidOperationException("Unknown preview refresh reason: " + refresh),
            });
        }

        internal void PollForTests() => observations.PollForTests();

        private void Publish(PreviewRefreshReason reason)
        {
            if (Volatile.Read(ref active) == 0)
            {
                return;
            }

            try
            {
                _ = refreshSource.RequestRefresh(new PreviewRefreshRequest
                {
                    ChangeSequence = Interlocked.Increment(ref changeSequence),
                    Reason = reason,
                });
            }
            catch (Exception ex)
            {
                Log("Windows display refresh publish failed: " + ex.Message);
            }
        }

        private static void Log(string message)
        {
            System.Diagnostics.Trace.WriteLine(message);
            try
            {
                Console.WriteLine(message);
            }
            catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref active, 0) == 0)
            {
                return;
            }

            settings.Changed -= OnSettingsChanged;
            features.Changed -= OnFeaturesChanged;
            try
            {
                // 観測処理の完了を待つ間は比較用ロックを保持しない。
                observations.Dispose();
            }
            finally
            {
                comparisons.Clear();
            }
        }

        private sealed class ComparisonState
        {
            internal long InvalidationRevision
            {
                get; set;
            }
            internal PreviewDisplayRouteDecision? LastDecision
            {
                get; set;
            }
        }
    }
}
