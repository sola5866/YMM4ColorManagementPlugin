using YMM4ColorManagementPlugin.Preview.Settings;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    /// <summary>
    /// 機能が有効な間、必要に応じて再描画を通知します。ウィンドウ登録と表示の観測は観測サービスが担当し、
    /// 観測結果の経路識別子を比較して通知が必要かをここで判断します。
    /// </summary>
    internal sealed class WindowsDisplayNotificationService : IDisposable
    {
        private readonly Action refreshSource;
        private readonly WindowsDisplayObservationService observations;
        private readonly PreviewSettingsService settings;
        private readonly ConditionalWeakTable<WindowsDisplayObservationService.WindowState, ComparisonState> comparisons = new();
        private int active = 1;

        internal WindowsDisplayNotificationService(
            Action refreshSource,
            IWindowsDisplaySnapshotProvider snapshots,
            bool startPolling = true,
            PreviewSettingsService? settings = null)
        {
            this.refreshSource = refreshSource
                ?? throw new ArgumentNullException(nameof(refreshSource));
            this.settings = settings ?? PreviewSettingsService.Current;
            this.settings.Changed += OnSettingsChanged;
            // 設定の確定通知はトーンと表示の有効状態を含む。
            try
            {
                observations = new WindowsDisplayObservationService(
                    snapshots, OnObserved, Publish, startPolling);
            }
            catch { this.settings.Changed -= OnSettingsChanged; throw; }
        }

        private void OnSettingsChanged(long revision) => Publish();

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
            var refresh = ManagedPresentationRefresh.Select(previous is null ? null :
                (previous.Generation, previous.TargetIdentity, previous.Parameters.MonitorProfileGeneration, previousRevision),
                (decision.Generation, decision.TargetIdentity, decision.Parameters.MonitorProfileGeneration, observation.InvalidationRevision));
            if (refresh is not null)
            {
                Publish();
            }
        }

        internal void PollForTests() => observations.PollForTests();

        private void Publish()
        {
            if (Volatile.Read(ref active) == 0)
            {
                return;
            }

            try
            {
                refreshSource();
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
