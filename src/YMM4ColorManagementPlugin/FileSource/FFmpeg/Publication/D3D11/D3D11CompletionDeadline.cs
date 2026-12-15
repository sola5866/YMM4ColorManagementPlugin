using System.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission
{
    internal readonly record struct D3D11CompletionBudget(TimeSpan Timeout, TimeSpan? MergedCopyTimeout = null,
        D3D11CompletionDeadline? Started = null)
    {
        public static implicit operator D3D11CompletionBudget(TimeSpan timeout) => new(timeout);

        internal D3D11CompletionDeadline Start(D3D11PendingCanonicalCompletion? pending = null) =>
            Started ?? new D3D11CompletionDeadline(MergedCopyTimeout is { } longer && pending?.HasPendingMergedCopy == true
                ? longer : Timeout);
    }

    // コピーと変換の待機に同じ期限を渡す。スリープが期限をまたいでも最後に一度照会する。
    internal readonly struct D3D11CompletionDeadline(TimeSpan timeout)
    {
        private readonly long expires = checked(Stopwatch.GetTimestamp() + (long)Math.Ceiling(
            timeout.TotalSeconds * Stopwatch.Frequency));

        internal void Wait(Func<bool> poll, bool usesFence, CancellationToken cancellationToken,
            GpuWaitProbe.WaitTrace? trace, string timeoutMessage)
        {
            var start = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (true)
            {
                var now = Stopwatch.GetTimestamp();
                var final = now >= expires;
                var ready = poll();
                trace?.Polled(now, Stopwatch.GetTimestamp(), ready);
                if (ready)
                {
                    trace?.Emit("complete");
                    return;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    trace?.Emit("canceled");
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (final)
                {
                    trace?.Emit("timeout");
                    throw new TimeoutException(timeoutMessage);
                }

                var pause = Stopwatch.GetTimestamp();
                if (pause >= expires)
                {
                    continue;
                }

                if (usesFence && Stopwatch.GetElapsedTime(start, pause) < TimeSpan.FromMilliseconds(8))
                {
                    spin.SpinOnce(sleep1Threshold: -1);
                }
                else if (cancellationToken.CanBeCanceled)
                {
                    // 要求の存続中だけ借りる。GPU にイベントハンドルを登録しない。
                    cancellationToken.WaitHandle.WaitOne(1);
                }
                else
                {
                    Thread.Sleep(1);
                }
                trace?.Slept(pause, Stopwatch.GetTimestamp());
            }
        }
    }
}
