using YMM4ColorManagementPlugin.Preview.DisplayState.DisplayConfig;
using YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;
namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    internal sealed class WindowsDisplaySnapshotProvider : IWindowsDisplaySnapshotProvider
    {
        private const long CacheMilliseconds = 200;
        private readonly object gate = new();
        private readonly Dictionary<IntPtr, CacheEntry> cache = [];
        private readonly Dictionary<IntPtr, long> windowGenerations = [];
        private readonly HashSet<IntPtr> removedWindows = [];
        private readonly Func<IntPtr, PreviewDisplaySnapshot> resolveDisplay;
        private readonly Func<IntPtr, PreviewDisplaySnapshot, MonitorColorProfileDescriptor?>
            resolveProfile;
        private readonly Func<PreviewDisplaySnapshot, WindowsDisplayCapabilityObservation>? resolveCapabilities;
        private long invalidationEpoch;

        internal WindowsDisplaySnapshotProvider()
            : this(
                WindowsDisplayConfigResolver.Resolve,
                PreviewMonitorColorManagement.TryGetMonitorProfileForDisplay,
                new WindowsDisplayCapabilitiesResolver().Observe)
        {
        }

        internal WindowsDisplaySnapshotProvider(
            Func<IntPtr, PreviewDisplaySnapshot> resolveDisplay,
            Func<IntPtr, PreviewDisplaySnapshot, MonitorColorProfileDescriptor?> resolveProfile)
            : this(resolveDisplay, resolveProfile, null)
        {
        }

        internal WindowsDisplaySnapshotProvider(
            Func<IntPtr, PreviewDisplaySnapshot> resolveDisplay,
            Func<IntPtr, PreviewDisplaySnapshot, MonitorColorProfileDescriptor?> resolveProfile,
            Func<PreviewDisplaySnapshot, WindowsDisplayCapabilityObservation>? resolveCapabilities)
        {
            this.resolveDisplay = resolveDisplay
                ?? throw new ArgumentNullException(nameof(resolveDisplay));
            this.resolveProfile = resolveProfile
                ?? throw new ArgumentNullException(nameof(resolveProfile));
            this.resolveCapabilities = resolveCapabilities;
        }

        public WindowsDisplayObservation ReadLatest(IntPtr hwnd)
        {
            lock (gate)
            {
                if (cache.TryGetValue(hwnd, out var latest))
                {
                    return latest.Observation;
                }

                var reason = removedWindows.Contains(hwnd)
                    ? "window-unregistered" : WindowsDisplayObservation.PendingReason;
                return new WindowsDisplayObservation(PreviewDisplaySnapshot.Unknown(hwnd, reason), null);
            }
        }

        public WindowsDisplayObservation Observe(IntPtr hwnd, bool force = false)
        {
            long epoch = -1;
            long windowGeneration = -1;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                lock (gate)
                {
                    if (removedWindows.Contains(hwnd))
                    {
                        return new WindowsDisplayObservation(
                            PreviewDisplaySnapshot.Unknown(hwnd, "window-unregistered"), null);
                    }
                    var now = Environment.TickCount64;
                    if (!force
                        && cache.TryGetValue(hwnd, out var cached)
                        && now - cached.ObservedAt < CacheMilliseconds)
                    {
                        return cached.Observation;
                    }
                    epoch = invalidationEpoch;
                    windowGeneration = windowGenerations.GetValueOrDefault(hwnd);
                }

                WindowsDisplayObservation observation;
                try
                {
                    var display = resolveDisplay(hwnd);
                    var profile = resolveProfile(hwnd, display);
                    if (resolveCapabilities is not null)
                    {
                        var capabilities = resolveCapabilities(display);
                        var after = resolveDisplay(hwnd);
                        var profileAfter = resolveProfile(hwnd, after);
                        // 2 回目の ICC 読み取り直後に表示状態を再取得し、読み取りの前後で一致するか調べる。
                        // Windows の API は一括で状態を取得できないため、照会を上限付きで繰り返して整合を確認する。
                        var final = resolveDisplay(hwnd);
                        if (display != after || after != final || !MonitorColorProfileDescriptor.SameProfile(profile, profileAfter)
                            || display.WindowHwnd != hwnd
                            || !string.Equals(capabilities.TargetGeneration, display.GenerationKey, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var values = capabilities.Values;
                        display = display
                            .WithDisplayLuminance(values?.MinLuminance, values?.MaxLuminance, values?.MaxFullFrameLuminance,
                                values?.LuminanceReason ?? capabilities.Reason)
                            .WithDisplayChromaticities(values?.RedPrimary, values?.GreenPrimary, values?.BluePrimary, values?.WhitePoint,
                                values?.ChromaticityReason ?? capabilities.Reason);
                        display = display with
                        {
                            CapabilityObservation = capabilities,
                            GenerationKey = display.GenerationKey + "|" + capabilities.GenerationKey,
                        };
                    }
                    observation = new WindowsDisplayObservation(display, profile);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine("Windows display acquisition failed: " + ex.Message);
                    observation = new WindowsDisplayObservation(
                        PreviewDisplaySnapshot.Unknown(hwnd, "display-observation-failed"), null);
                }
                lock (gate)
                {
                    if (!removedWindows.Contains(hwnd)
                        && epoch == invalidationEpoch
                        && windowGeneration == windowGenerations.GetValueOrDefault(hwnd))
                    {
                        // 同じ取得内容なら前回のオブジェクトと世代を再利用する。変換もこのバイト列を借りる。
                        var profile = observation.MonitorProfile;
                        if (cache.TryGetValue(hwnd, out var previous)
                            && MonitorColorProfileDescriptor.SameProfile(previous.Observation.MonitorProfile, profile))
                        {
                            profile = previous.Observation.MonitorProfile;
                        }

                        observation = observation with
                        {
                            InvalidationRevision = epoch,
                            MonitorProfile = profile
                        };
                        cache[hwnd] = new CacheEntry(observation, Environment.TickCount64);
                        return observation;
                    }
                }
            }
            var failed = new WindowsDisplayObservation(
                PreviewDisplaySnapshot.Unknown(hwnd, "snapshot-invalidated-during-observation"), null)
            {
                InvalidationRevision = epoch
            };
            lock (gate)
            {
                if (!removedWindows.Contains(hwnd) && epoch == invalidationEpoch
                    && windowGeneration == windowGenerations.GetValueOrDefault(hwnd))
                {
                    cache[hwnd] = new CacheEntry(failed, Environment.TickCount64);
                }
            }
            return failed;
        }

        public void Register(IntPtr hwnd)
        {
            lock (gate)
            {
                cache.Remove(hwnd);
                removedWindows.Remove(hwnd);
                windowGenerations[hwnd] = windowGenerations.GetValueOrDefault(hwnd) + 1;
            }
        }

        public void Invalidate()
        {
            lock (gate)
            {
                invalidationEpoch++;
                cache.Clear();
            }
        }

        public void Remove(IntPtr hwnd)
        {
            lock (gate)
            {
                cache.Remove(hwnd);
                removedWindows.Add(hwnd);
                windowGenerations[hwnd] = windowGenerations.GetValueOrDefault(hwnd) + 1;
            }
        }

        private sealed record CacheEntry(
            WindowsDisplayObservation Observation,
            long ObservedAt);
    }
}
