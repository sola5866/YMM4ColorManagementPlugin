using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YMM4ColorManagementPlugin.Preview.Settings;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Preview.Connection
{
    // SDKへの任意接続を解決する。単体の標準補正は接続なしで動作する。
    internal static class PreviewDisplayConnection
    {
        private static readonly OptionalColorManagementFeature<object> timelineReader = new("timeline-rgb-read", 1, "bundled");
        private sealed record DirectBinding(DirectPreviewCallbacks Callbacks);
        private static DirectBinding? direct;
        internal static DirectPreviewCallbacks? Direct => Volatile.Read(ref direct)?.Callbacks;
        // 接続が解決する前は、標準 Output の RGB を sRGB と仮定できない。
        internal static bool StockIsKnownSrgb => timelineReader.Current.Reason is
            "host-not-installed" or "feature-disabled" or "host-initialization-failed";

        internal static void Prepare(Action refresh, Func<ITimelineSource, bool> trackSource)
        {
            timelineReader.Prepare();
            if (direct is null && timelineReader.Current.Endpoint is { } reads &&
                PreviewAdapterProvider.OpenDirect(reads, refresh, trackSource) is { } callbacks)
            {
                Volatile.Write(ref direct, new(callbacks));
            }
        }

        internal static (bool CoreAvailable, bool ColorAvailable, string Behavior, string CoreReason, string ColorReason,
            bool? ControlsAvailable, string Owner, bool ImageFailure, bool ToneApplied, string ToneReason) ReadStatus()
            => Direct?.ReadStatus() ??
                (false, false, "NativeStandard", "core-unavailable", "core-unavailable", false,
                    "Inactive", false, false, "preview-not-observed");

        internal static void ClearDirect() => Volatile.Write(ref direct, null);

        internal static PreviewDisplayFeature GetDisplayObservations() => ManagedDisplayObservations.Create();

        internal static (string, double, bool, long) CaptureSettings()
        {
            var snapshot = PreviewSettingsService.Current.Snapshot;
            return (snapshot.Tone.Method, snapshot.Tone.DisplayPeakLuminanceNits,
                snapshot.Features.ColorDisplayEnabled, snapshot.Generation);
        }

        internal static (bool, string) WriteTone(string method, double peak, long generation)
        {
            var accepted = PreviewSettingsService.Current.TryWriteTone(method, peak, generation, out var reason);
            return (accepted, reason);
        }

        internal static IDisposable SubscribeSettings(Action changed)
        {
            var settings = PreviewSettingsService.Current;
            void Notify(long _) => changed();
            settings.Changed += Notify;
            return new Subscription(() => settings.Changed -= Notify);
        }

        private sealed class Subscription(Action remove) : IDisposable
        {
            private Action? release = remove;
            public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
        }
    }
}
