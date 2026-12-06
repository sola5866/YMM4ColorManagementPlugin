using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using Microsoft.Win32;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.DisplayState
{
    /// <summary>
    /// ネイティブ通知、定期照会、ウィンドウ登録の寿命を管理します。
    /// 確定した表示情報と無効化の通知を、機能の有効化を管理する側へ渡します。
    /// 経路の構築と提示先の識別子の比較は、受信側が担当します。
    /// </summary>
    internal sealed class WindowsDisplayObservationService : IDisposable
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
        private readonly object gate = new();
        private Action<WindowState, WindowsDisplayObservation>? observed;
        private Action<PreviewRefreshReason>? invalidated;
        private readonly IWindowsDisplaySnapshotProvider snapshots;
        private readonly Dictionary<IntPtr, WindowState> windows = [];
        private readonly Timer timer;
        private readonly bool systemEventsSubscribed;
        private readonly bool startPolling;
        private long refreshRequests;
        private int polling;
        private int active = 1;

        internal WindowsDisplayObservationService(
            IWindowsDisplaySnapshotProvider snapshots,
            Action<WindowState, WindowsDisplayObservation> observed,
            Action<PreviewRefreshReason> invalidated,
            bool startPolling = true)
        {
            this.observed = observed ?? throw new ArgumentNullException(nameof(observed));
            this.invalidated = invalidated ?? throw new ArgumentNullException(nameof(invalidated));
            this.snapshots = snapshots
                ?? throw new ArgumentNullException(nameof(snapshots));
            this.startPolling = startPolling;
            // 購読した直後に通知が届く可能性があるため、先に停止状態のタイマーを作る。
            timer = new Timer(Poll, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            try
            {
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
                systemEventsSubscribed = true;
            }
            catch (Exception ex)
            {
                try
                {
                    SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                    SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                }
                catch
                {
                }
                Log("Windows display notifications unavailable; polling remains active: " + ex.Message);
            }
            try
            {
                if (startPolling)
                {
                    timer.Change(PollInterval, PollInterval);
                }
            }
            catch
            {
                if (systemEventsSubscribed)
                {
                    SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                    SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                }
                timer.Dispose();
                this.observed = null;
                this.invalidated = null;
                throw;
            }
        }

        internal IDisposable RegisterWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return EmptyLease.Instance;
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref active) == 0, this);
                if (windows.TryGetValue(hwnd, out var current))
                {
                    current.ReferenceCount++;
                }
                else
                {
                    snapshots.Register(hwnd);
                    windows.Add(hwnd, new WindowState());
                }
            }
            RequestObservation();
            return new WindowLease(this, hwnd);
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            if (Volatile.Read(ref active) == 0)
            {
                return;
            }

            snapshots.Invalidate();
            invalidated?.Invoke(PreviewRefreshReason.ExternalDisplayStateChanged);
            RequestObservation();
        }

        private void OnUserPreferenceChanged(
            object sender,
            UserPreferenceChangedEventArgs e)
        {
            if (Volatile.Read(ref active) == 0
                || e.Category is not (UserPreferenceCategory.Color
                    or UserPreferenceCategory.Desktop
                    or UserPreferenceCategory.General))
            {
                return;
            }
            snapshots.Invalidate();
            invalidated?.Invoke(PreviewRefreshReason.MonitorColorProfileChanged);
            RequestObservation();
        }

        private void RequestObservation()
        {
            lock (gate)
            {
                if (active == 0 || !startPolling)
                {
                    return;
                }

                refreshRequests++;
                timer.Change(TimeSpan.Zero, PollInterval);
            }
        }

        private void Poll(object? state)
        {
            if (Volatile.Read(ref active) == 0
                || Interlocked.CompareExchange(ref polling, 1, 0) != 0)
            {
                return;
            }
            long requests;
            lock (gate)
            {
                requests = refreshRequests;
            }

            try
            {
                KeyValuePair<IntPtr, WindowState>[] registrations;
                lock (gate)
                {
                    registrations = windows.ToArray();
                }

                foreach (var registration in registrations)
                {
                    try
                    {
                        var observation = snapshots.Observe(registration.Key, force: true);
                        lock (gate)
                        {
                            if (!windows.TryGetValue(registration.Key, out var current)
                                || !ReferenceEquals(current, registration.Value))
                            {
                                continue;
                            }
                        }
                        // 観測用ロックを解放してから確定済みの値を通知する。
                        // 受信側は計画や比較にこの値を使い、再照会の必要はない。
                        if (Volatile.Read(ref active) != 0)
                        {
                            observed?.Invoke(registration.Value, observation);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 受信側の経路計画で発生した例外をここで受け止める。
                        // 計画に失敗しても観測サービスの通知処理を継続できるようにする。
                        Log("Windows display observation failed: " + ex.Message);
                    }
                }
            }
            finally
            {
                lock (gate)
                {
                    Volatile.Write(ref polling, 0);
                    if (active != 0 && startPolling && requests != refreshRequests)
                    {
                        timer.Change(TimeSpan.Zero, PollInterval);
                    }
                }
            }
        }

        internal void PollForTests() => Poll(null);

        private void Unregister(IntPtr hwnd)
        {
            lock (gate)
            {
                if (!windows.TryGetValue(hwnd, out var window))
                {
                    return;
                }

                if (--window.ReferenceCount > 0)
                {
                    return;
                }

                windows.Remove(hwnd);
            }
            snapshots.Remove(hwnd);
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
            lock (gate)
            {
                if (Interlocked.Exchange(ref active, 0) == 0)
                {
                    return;
                }
            }
            try
            {
                if (systemEventsSubscribed)
                {
                    SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                    SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
                }
            }
            finally
            {
                try
                {
                    using var stopped = new ManualResetEvent(false);
                    if (timer.Dispose(stopped))
                    {
                        stopped.WaitOne();
                    }

                    lock (gate)
                    {
                        windows.Clear();
                    }

                    snapshots.Invalidate();
                }
                finally
                {
                    observed = null;
                    invalidated = null;
                }
            }
        }

        internal sealed class WindowState
        {
            internal int ReferenceCount { get; set; } = 1;
        }

        private sealed class WindowLease(
            WindowsDisplayObservationService owner,
            IntPtr hwnd) : IDisposable
        {
            private WindowsDisplayObservationService? current = owner;

            public void Dispose() => Interlocked.Exchange(ref current, null)
                ?.Unregister(hwnd);
        }

        private sealed class EmptyLease : IDisposable
        {
            internal static EmptyLease Instance { get; } = new();
            public void Dispose()
            {
            }
        }
    }
}
