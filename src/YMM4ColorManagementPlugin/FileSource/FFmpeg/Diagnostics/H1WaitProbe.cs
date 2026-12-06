// GPU完了待ちの時系列を診断用に記録する。
using System.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics
{
    // 任意で記録する CPU 時刻の計測。GPU の完了は、イベントクエリで最後に未完了を観測してから
    // 最初に完了を観測するまでの区間に含まれる。完了時刻そのものは得られない。
    internal static class H1WaitProbe
    {
        internal const string EnvironmentVariable = "YMM4_VIDEO_INPUT_H1_WAIT_PROBE";
        private static readonly AsyncLocal<long> Frame = new();
        private static long nextFrameId;

        internal static bool Enabled => VideoInputRuntimeDiagnostics.IsEnabled
            && Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";
        internal static long CurrentFrameId => Frame.Value;
        internal static long NewFrameId() => VideoInputRuntimeDiagnostics.IsEnabled
            ? Interlocked.Increment(ref nextFrameId) : 0;

        internal static IDisposable Enter(long frameId)
        {
            var previous = Frame.Value;
            Frame.Value = frameId;
            return new Scope(previous);
        }

        internal static WaitTrace? Begin(string stage, long frameId = 0)
        {
            if (!Enabled || (frameId == 0 && Frame.Value == 0))
            {
                return null;
            }

            return new WaitTrace(stage, frameId != 0 ? frameId : Frame.Value);
        }

        internal sealed class WaitTrace(string stage, long frameId)
        {
            private long submitted;
            private long firstPoll;
            private long lastNotReady;
            private long detected;
            private long queryTicks;
            private long sleepTicks;
            private long maxSleepTicks;
            private int polls;
            private int notReadyPolls;
            private int sleeps;

            internal void Submitted() => submitted = Stopwatch.GetTimestamp();

            internal void Polled(long start, long end, bool ready)
            {
                if (firstPoll == 0)
                {
                    firstPoll = start;
                }

                polls++;
                queryTicks += end - start;
                if (ready)
                {
                    detected = end;
                }
                else
                {
                    notReadyPolls++;
                    lastNotReady = end;
                }
            }

            internal void Slept(long start, long end)
            {
                var elapsed = end - start;
                sleeps++;
                sleepTicks += elapsed;
                maxSleepTicks = Math.Max(maxSleepTicks, elapsed);
            }

            internal void Emit(string outcome)
            {
                var frequency = Stopwatch.Frequency;
                VideoInputRuntimeDiagnostics.Write(new
                {
                    timestamp = DateTimeOffset.Now,
                    kind = "video-input-h1-wait-probe",
                    processId = Environment.ProcessId,
                    frameId,
                    stage,
                    outcome,
                    frequency,
                    submitted,
                    firstPoll,
                    lastNotReady,
                    detected,
                    polls,
                    notReadyPolls,
                    sleeps,
                    queryMs = queryTicks * 1000.0 / frequency,
                    sleepMs = sleepTicks * 1000.0 / frequency,
                    maxSleepMs = maxSleepTicks * 1000.0 / frequency,
                    submitToDetectionMs = submitted != 0 && detected != 0
                        ? (detected - submitted) * 1000.0 / frequency : (double?)null,
                });
            }
        }

        private sealed class Scope(long previous) : IDisposable
        {
            public void Dispose() => Frame.Value = previous;
        }
    }
}
