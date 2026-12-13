// 動画入力の実行イベントを診断ログへ記録する。
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics
{
    internal static class VideoInputRuntimeDiagnostics
    {
        internal const string DirectoryEnvironmentVariable = "YMM4_VIDEO_INPUT_DIAGNOSTICS_DIRECTORY";
        private static readonly object WriteGate = new();
        private static readonly Queue<(string Path, object Value)> PendingWrites = new();
        private static Task writeTask = Task.CompletedTask;
        private static bool writerRunning;

        internal static bool IsEnabled =>
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable));

        internal static string NormalizeSourcePath(string? sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                return "";
            }

            try
            {
                return Path.GetFullPath(sourcePath.Trim());
            }
            catch { return ""; }
        }

        internal static void RuntimeAttestation(
            string ownerIdentity,
            int activeSourceOwnerCount) => Write(new
            {
                timestamp = DateTimeOffset.Now,
                plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                kind = "video-input-independent-runtime-attestation",
                processId = Environment.ProcessId,
                sourceMode = "TypedAdapter",
                activeSourceOwnerIdentity = ownerIdentity,
                activeSourceOwnerCount,
            });

        internal static void FrameCommit(
            long sourceInstanceId,
            string sourcePath,
            long generation,
            long requestedTicks,
            int requestedFrame,
            DecodedFrameTiming timing,
            SourceRgbReconstructionPlan plan,
            CanonicalExecutionBackend backend) => Write(new
            {
                timestamp = DateTimeOffset.Now,
                stopwatchTimestamp = Stopwatch.GetTimestamp(),
                stopwatchFrequency = Stopwatch.Frequency,
                plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                kind = "video-input-frame-commit",
                processId = Environment.ProcessId,
                h1FrameId = GpuWaitProbe.CurrentFrameId,
                sourceInstanceId,
                sourceIdentity = NormalizeSourcePath(sourcePath),
                file = Path.GetFileName(sourcePath),
                generation,
                requestedTicks,
                requestedFrame,
                selectedRawTimestamp = timing.RawTimestamp,
                selectedTimelineTicks = timing.TimelineTicks,
                selectedDurationTicks = timing.DurationTicks,
                status = "AppliedCanonical",
                backend = backend.ToString(),
                PixelFormat = "R32G32B32A32_Float",
                reason = "independent-ffmpeg-to-canonical",
                selectedProfile = DescribeProfile(plan.SourceColor),
                selectedRange = plan.SourceColor.Range.ToString(),
            });

        internal static void DeviceWarningChannelStarted(
            bool available,
            bool probeDetected,
            string? verificationDetail,
            string? failure) => Write(new
            {
                timestamp = DateTimeOffset.Now,
                plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                kind = "video-input-device-warning-channel",
                processId = Environment.ProcessId,
                phase = "started",
                available,
                probeDetected,
                verificationDetail,
                failure,
            });

        internal static void DeviceWarningChannelCompleted(
            bool available,
            bool probeDetected,
            int warningCount,
            string? failure) => Write(new
            {
                timestamp = DateTimeOffset.Now,
                plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
                kind = "video-input-device-warning-channel",
                processId = Environment.ProcessId,
                phase = "completed",
                available,
                probeDetected,
                warningCount,
                failure,
            });

        internal static void DeviceWarning(VideoInputDxgiWarning warning) => Write(new
        {
            timestamp = DateTimeOffset.Now,
            plugin = "YMM4ColorManagementPlugin.FileSource.FFmpeg",
            kind = "video-input-device-warning",
            processId = Environment.ProcessId,
            producer = warning.Producer,
            category = warning.Category,
            severity = warning.Severity,
            id = warning.Id,
            description = warning.Description,
        });

        internal static void Write(object value)
        {
            try
            {
                var directory = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
                if (string.IsNullOrWhiteSpace(directory))
                {
                    return;
                }

                var path = Path.Combine(Path.GetFullPath(directory), "diagnostics.jsonl");
                lock (WriteGate)
                {
                    PendingWrites.Enqueue((path, value));
                    if (!writerRunning)
                    {
                        writerRunning = true;
                        writeTask = Task.Run(DrainWrites);
                    }
                }
            }
            catch (Exception error)
            {
                try
                {
                    Trace.WriteLine(
                        $"Video input runtime diagnostics failed: {error.GetType().Name}: {error.Message}",
                        "YMM4ColorManagementPlugin.FileSource.FFmpeg");
                }
                catch { }
            }
        }

        internal static void Flush() => Volatile.Read(ref writeTask).GetAwaiter().GetResult();

        private static void DrainWrites()
        {
            while (true)
            {
                (string Path, object Value) pending;
                lock (WriteGate)
                {
                    if (!PendingWrites.TryDequeue(out pending))
                    {
                        writerRunning = false;
                        return;
                    }
                }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(pending.Path)!);
                    File.AppendAllText(pending.Path,
                        JsonSerializer.Serialize(pending.Value) + Environment.NewLine);
                }
                catch (Exception error)
                {
                    try
                    {
                        Trace.WriteLine(
                            $"Video input runtime diagnostics failed: {error.GetType().Name}: {error.Message}",
                            "YMM4ColorManagementPlugin.FileSource.FFmpeg");
                    }
                    catch { }
                }
            }
        }

        private static string DescribeProfile(ResolvedSourceColor sourceColor) =>
            (sourceColor.Primaries, sourceColor.Transfer) switch
            {
                (DecodedColorPrimaries.Bt709, DecodedColorTransfer.Srgb) => "Srgb",
                (DecodedColorPrimaries.Bt709, DecodedColorTransfer.Bt709) => "SdrBt709",
                (DecodedColorPrimaries.Bt2020, DecodedColorTransfer.Bt709) => "SdrBt2020",
                (DecodedColorPrimaries.Smpte170M, DecodedColorTransfer.Smpte170M) => "SdrBt601525",
                (DecodedColorPrimaries.Bt470Bg, DecodedColorTransfer.Smpte170M) => "SdrBt601625",
                (DecodedColorPrimaries.Bt2020, DecodedColorTransfer.Pq) => "HdrBt2100Pq",
                (DecodedColorPrimaries.Bt2020, DecodedColorTransfer.Hlg) => "HdrBt2100Hlg",
                _ => "Unsupported",
            };

    }
}
