// 動画入力が保持する資源の数を診断用に集計する。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics
{
    internal static class VideoInputResourceInventory
    {
        private static readonly object Gate = new();
        private static long nextSourceId;
        private static int liveSources;
        private static int maxLiveSources;
        private static int liveGpuConverters;
        private static int maxLiveGpuConverters;
        private static int liveGpuLeases;
        private static int maxLiveGpuLeases;
        private static int quarantinedGpuSlots;
        private static int liveNativeHardwareDecoders;
        private static int maxLiveNativeHardwareDecoders;
        private static int liveNativeHardwareFrames;
        private static int maxLiveNativeHardwareFrames;
        private static int livePendingGpuCopies;
        private static int maxLivePendingGpuCopies;
        private static VideoInputDxgiWarningObserver? dxgiWarningObserver;
        private static bool dxgiWarningObservationActive;

        internal static SourceLease SourceStarted(string sourcePath = "")
        {
            long sourceId;
            lock (Gate)
            {
                sourceId = checked(++nextSourceId);
                liveSources++;
                maxLiveSources = Math.Max(maxLiveSources, liveSources);
                if (liveSources == 1
                    && VideoInputRuntimeDiagnostics.IsEnabled
                    && !dxgiWarningObservationActive)
                {
                    StartDxgiWarningObservationLocked();
                }
            }
            Write("source-started", terminal: false, sourceId, sourcePath);
            return new SourceLease(sourceId, sourcePath, SourceStopped);
        }

        internal static void HardwareDecoderStarted()
        {
            lock (Gate)
            {
                liveNativeHardwareDecoders++;
                maxLiveNativeHardwareDecoders = Math.Max(
                    maxLiveNativeHardwareDecoders, liveNativeHardwareDecoders);
            }
            Write("hardware-decoder-started", terminal: false, sourceInstanceId: 0);
        }

        internal static void GpuConverterStarted()
        {
            lock (Gate)
            {
                liveGpuConverters++;
                maxLiveGpuConverters = Math.Max(maxLiveGpuConverters, liveGpuConverters);
            }
        }

        internal static void GpuConverterStopped()
        {
            lock (Gate)
            {
                liveGpuConverters--;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
        }

        internal static void GpuLeaseStarted()
        {
            lock (Gate)
            {
                liveGpuLeases++;
                maxLiveGpuLeases = Math.Max(maxLiveGpuLeases, liveGpuLeases);
            }
        }

        internal static void GpuLeaseStopped()
        {
            lock (Gate)
            {
                liveGpuLeases--;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
        }

        internal static void GpuSlotQuarantined()
        {
            lock (Gate)
            {
                quarantinedGpuSlots++;
            }
        }

        internal static void GpuQuarantinedSlotsDisposed(int count)
        {
            lock (Gate)
            {
                quarantinedGpuSlots -= count;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
        }

        internal static void HardwareDecoderStopped()
        {
            lock (Gate)
            {
                liveNativeHardwareDecoders--;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
            Write("hardware-decoder-stopped", terminal: false, sourceInstanceId: 0);
        }

        internal static void HardwareFrameStarted()
        {
            lock (Gate)
            {
                liveNativeHardwareFrames++;
                maxLiveNativeHardwareFrames = Math.Max(
                    maxLiveNativeHardwareFrames, liveNativeHardwareFrames);
            }
            Write("hardware-frame-started", terminal: false, sourceInstanceId: 0);
        }

        internal static void HardwareFrameStopped()
        {
            lock (Gate)
            {
                liveNativeHardwareFrames--;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
            Write("hardware-frame-stopped", terminal: false, sourceInstanceId: 0);
        }

        internal static void PendingGpuCopyStarted()
        {
            lock (Gate)
            {
                livePendingGpuCopies++;
                maxLivePendingGpuCopies = Math.Max(maxLivePendingGpuCopies, livePendingGpuCopies);
            }
        }

        internal static void PendingGpuCopyStopped()
        {
            lock (Gate)
            {
                livePendingGpuCopies--;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
        }

        internal static void WriteTerminal(
            int liveNativeFormats,
            int liveNativeDecoders,
            int liveNativePackets,
            int liveNativeFrames,
            int liveWorkers)
        {
            Snapshot snapshot;
            lock (Gate)
            {
                snapshot = Capture();
            }

            var terminal = snapshot.LiveSources == 0
                && snapshot.LiveGpuConverters == 0
                && snapshot.LiveGpuLeases == 0
                && snapshot.QuarantinedGpuSlots == 0
                && snapshot.LiveNativeHardwareDecoders == 0
                && snapshot.LiveNativeHardwareFrames == 0
                && snapshot.LivePendingGpuCopies == 0
                && liveNativeFormats == 0
                && liveNativeDecoders == 0
                && liveNativePackets == 0
                && liveNativeFrames == 0
                && liveWorkers == 0;
            lock (Gate)
            {
                if (dxgiWarningObservationActive)
                {
                    CompleteDxgiWarningObservationLocked();
                }
            }
            Write(
                "component-terminal",
                terminal,
                sourceInstanceId: 0,
                sourcePath: "",
                liveNativeFormats,
                liveNativeDecoders,
                liveNativePackets,
                liveNativeFrames,
                liveWorkers);
            VideoInputRuntimeDiagnostics.Flush();
        }

        internal static Snapshot CaptureForTests()
            => CaptureCurrent();

        internal static Snapshot CaptureCurrent()
        {
            lock (Gate)
            {
                return Capture();
            }
        }

        internal static void ResetForTests()
        {
            lock (Gate)
            {
                if (livePendingGpuCopies != 0)
                {
                    throw new InvalidOperationException("Cannot reset an inventory with an in-flight GPU copy.");
                }

                nextSourceId = 0;
                liveSources = 0;
                maxLiveSources = 0;
                liveGpuConverters = 0;
                maxLiveGpuConverters = 0;
                liveGpuLeases = 0;
                maxLiveGpuLeases = 0;
                quarantinedGpuSlots = 0;
                liveNativeHardwareDecoders = 0;
                maxLiveNativeHardwareDecoders = 0;
                liveNativeHardwareFrames = 0;
                maxLiveNativeHardwareFrames = 0;
                maxLivePendingGpuCopies = 0;
                dxgiWarningObserver?.Dispose();
                dxgiWarningObserver = null;
                dxgiWarningObservationActive = false;
            }
        }

        private static void SourceStopped(long sourceId, string sourcePath)
        {
            lock (Gate)
            {
                liveSources--;
                CompleteDxgiWarningObservationIfIdleLocked();
            }
            Write("source-stopped", terminal: false, sourceId, sourcePath);
        }

        private static Snapshot Capture() => new(
            liveSources,
            maxLiveSources,
            liveGpuConverters,
            maxLiveGpuConverters,
            liveGpuLeases,
            maxLiveGpuLeases,
            quarantinedGpuSlots,
            liveNativeHardwareDecoders,
            maxLiveNativeHardwareDecoders,
            liveNativeHardwareFrames,
            maxLiveNativeHardwareFrames,
            livePendingGpuCopies,
            maxLivePendingGpuCopies);

        private static void Write(
            string reason,
            bool terminal,
            long sourceInstanceId,
            string sourcePath = "",
            int liveNativeFormats = 0,
            int liveNativeDecoders = 0,
            int liveNativePackets = 0,
            int liveNativeFrames = 0,
            int liveWorkers = 0)
        {
            try
            {
                Snapshot snapshot;
                lock (Gate)
                {
                    snapshot = Capture();
                }

                var value = new
                {
                    timestamp = DateTimeOffset.Now,
                    plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                    kind = "video-input-resource-inventory",
                    processId = Environment.ProcessId,
                    reason,
                    terminal,
                    sourceInstanceId,
                    sourceIdentity = VideoInputRuntimeDiagnostics.NormalizeSourcePath(sourcePath),
                    liveSources = snapshot.LiveSources,
                    maxLiveSources = snapshot.MaxLiveSources,
                    gpuCanonicalResourceTelemetryAvailable = snapshot.MaxLiveGpuConverters > 0,
                    gpuCanonicalPublicationState = snapshot.LiveGpuConverters > 0
                        ? "route-available" : "route-unavailable",
                    liveGpuConverters = snapshot.LiveGpuConverters,
                    maxLiveGpuConverters = snapshot.MaxLiveGpuConverters,
                    liveGpuLeases = snapshot.LiveGpuLeases,
                    maxLiveGpuLeases = snapshot.MaxLiveGpuLeases,
                    liveNativeHardwareDecoders = snapshot.LiveNativeHardwareDecoders,
                    maxLiveNativeHardwareDecoders = snapshot.MaxLiveNativeHardwareDecoders,
                    liveNativeHardwareFrames = snapshot.LiveNativeHardwareFrames,
                    maxLiveNativeHardwareFrames = snapshot.MaxLiveNativeHardwareFrames,
                    livePendingGpuCopies = snapshot.LivePendingGpuCopies,
                    maxLivePendingGpuCopies = snapshot.MaxLivePendingGpuCopies,
                    h1CompletedInputCopyCount = FfmpegD3D11VaSurfaceCopier.CompletedCopyCount,
                    h1CompletedInputCopyBytes = FfmpegD3D11VaSurfaceCopier.CompletedCopyBytes,
                    liveNativeFormats,
                    liveNativeDecoders,
                    liveNativePackets,
                    liveNativeFrames,
                    liveWorkers,
                };
                if (snapshot.MaxLiveGpuConverters > 0)
                {
                    VideoInputRuntimeDiagnostics.Write(new
                    {
                        timestamp = DateTimeOffset.Now,
                        plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                        kind = "video-input-gpu-resource-inventory",
                        processId = Environment.ProcessId,
                        reason,
                        terminal,
                        liveConverters = snapshot.LiveGpuConverters,
                        maxLiveConverters = snapshot.MaxLiveGpuConverters,
                        liveLeases = snapshot.LiveGpuLeases,
                        maxLiveLeases = snapshot.MaxLiveGpuLeases,
                        quarantinedSlots = snapshot.QuarantinedGpuSlots,
                    });
                }

                VideoInputRuntimeDiagnostics.Write(value);
            }
            catch { }
        }

        internal readonly record struct Snapshot(
            int LiveSources,
            int MaxLiveSources,
            int LiveGpuConverters,
            int MaxLiveGpuConverters,
            int LiveGpuLeases,
            int MaxLiveGpuLeases,
            int QuarantinedGpuSlots,
            int LiveNativeHardwareDecoders,
            int MaxLiveNativeHardwareDecoders,
            int LiveNativeHardwareFrames,
            int MaxLiveNativeHardwareFrames,
            int LivePendingGpuCopies,
            int MaxLivePendingGpuCopies);

        private static void StartDxgiWarningObservationLocked()
        {
            dxgiWarningObservationActive = true;
            var available = VideoInputDxgiWarningObserver.TryCreate(out var observer, out var failure);
            dxgiWarningObserver = observer;
            VideoInputRuntimeDiagnostics.DeviceWarningChannelStarted(
                available,
                observer?.ProbeDetected ?? false,
                observer?.VerificationDetail,
                failure);
        }

        // 診断用 COM の寿命は、ネイティブ処理の終了確認とは独立している。
        // 入力ソースの借用は非同期の片付けまで続く。外に渡した GPU の借用はその後も残る場合がある。
        // 途中でログが無効になることがあるため、IsEnabled によらず解放する。
        private static void CompleteDxgiWarningObservationIfIdleLocked()
        {
            if (dxgiWarningObservationActive && liveSources == 0
                && liveGpuConverters == 0 && liveGpuLeases == 0 && quarantinedGpuSlots == 0
                && liveNativeHardwareDecoders == 0 && liveNativeHardwareFrames == 0 && livePendingGpuCopies == 0)
            {
                CompleteDxgiWarningObservationLocked();
            }
        }

        private static void CompleteDxgiWarningObservationLocked()
        {
            dxgiWarningObservationActive = false;
            var observer = dxgiWarningObserver;
            dxgiWarningObserver = null;
            if (observer is null)
            {
                VideoInputRuntimeDiagnostics.DeviceWarningChannelCompleted(
                    available: false,
                    probeDetected: false,
                    warningCount: 0,
                    failure: "observer-unavailable");
                return;
            }
            var probeDetected = observer.ProbeDetected;
            var observation = observer.Complete();
            foreach (var warning in observation.Warnings)
            {
                VideoInputRuntimeDiagnostics.DeviceWarning(warning);
            }

            VideoInputRuntimeDiagnostics.DeviceWarningChannelCompleted(
                available: true,
                probeDetected,
                observation.Warnings.Count,
                observation.Failure);
        }

        internal sealed class SourceLease(
            long sourceInstanceId,
            string sourcePath,
            Action<long, string> release) : IDisposable
        {
            private Action<long, string>? release = release;

            internal long SourceInstanceId { get; } = sourceInstanceId;
            internal string SourcePath { get; } = VideoInputRuntimeDiagnostics.NormalizeSourcePath(sourcePath);

            public void Dispose() =>
                Interlocked.Exchange(ref release, null)?.Invoke(SourceInstanceId, SourcePath);
        }
    }
}
