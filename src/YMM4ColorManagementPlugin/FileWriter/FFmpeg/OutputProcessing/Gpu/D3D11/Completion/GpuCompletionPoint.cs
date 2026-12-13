using System.Collections.Concurrent;
using System.Diagnostics;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion
{
    /// <summary>一つのスロットを専有する間、発行した命令の完了をジョブのキュー上で追跡します。</summary>
    internal sealed class GpuCompletionPoint(GpuCompletionQueue queue, ID3D11Query? query) : IDisposable
    {
        private static readonly TimeSpan timeout = TimeSpan.FromSeconds(10);
        private static readonly ConcurrentBag<EventWaitHandle> isolatedNotifications = [];
        private readonly EventWaitHandle? notification = query is null ? new AutoResetEvent(false) : null;
        private ulong target;
        private bool pending, retired;

        internal long SlotGeneration { get; private set; }
        internal long Sequence { get; private set; }
        internal long QueueId => queue.QueueId;

        /// <summary>同じスロットの前回分を回収した後、命令投入時のロック内で呼びます。</summary>
        internal void Signal(long slotGeneration, long sequence)
        {
            ObjectDisposedException.ThrowIf(retired, this);
            if (pending)
            {
                throw new InvalidOperationException("The GPU completion point is still pending.");
            }

            SlotGeneration = slotGeneration;
            Sequence = sequence;
            pending = true;
            try
            {
                target = queue.Signal(query);
            }
            catch
            {
                Quarantine();
                throw;
            }
        }

        internal void Wait(CancellationToken cancellation)
        {
            ObjectDisposedException.ThrowIf(retired, this);
            if (!pending)
            {
                throw new InvalidOperationException("The GPU completion point has not been submitted.");
            }

            try
            {
                cancellation.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                if (query is null)
                {
                    WaitForFence(started, cancellation);
                }
                else
                {
                    WaitForQuery(query, started, cancellation);
                }

                queue.CheckDevice();
                pending = false;
            }
            catch
            {
                Quarantine();
                throw;
            }
        }

        private void WaitForFence(long started, CancellationToken cancellation)
        {
            if (queue.FenceReached(target))
            {
                return;
            }

            // イベント登録後は通知を消費し、今回の目標値も確認してから次のフレームへ渡す。
            queue.RegisterNotification(target, notification!);
            while (!notification!.WaitOne(10))
            {
                CheckWait(started, cancellation);
            }

            if (!queue.FenceReached(target))
            {
                throw new InvalidOperationException("GPU fence notification preceded completion.");
            }
        }

        private void WaitForQuery(ID3D11Query completion, long started, CancellationToken cancellation)
        {
            using var delay = new QueryPollDelay();
            while (!queue.Poll(completion))
            {
                CheckWait(started, cancellation);
                delay.Pause();
            }
        }

        private void CheckWait(long started, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            queue.CheckDevice();
            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                throw new TimeoutException($"GPU completion timed out (queue {QueueId}, slot generation {SlotGeneration}, sequence {Sequence}).");
            }
        }

        internal void Quarantine()
        {
            if (retired)
            {
                return;
            }

            retired = true;
            if (query is not null)
            {
                NativeResourceIsolation.Retain([query]);
            }
            else
            {
                // ドライバーが後から通知する可能性があるため、登録先のハンドルも閉じない。
                isolatedNotifications.Add(notification!);
            }

            queue.Quarantine();
        }

        public void Dispose()
        {
            if (retired)
            {
                return;
            }

            if (pending)
            {
                Quarantine();
                return;
            }

            retired = true;
            query?.Dispose();
            notification?.Dispose();
        }
    }
}
