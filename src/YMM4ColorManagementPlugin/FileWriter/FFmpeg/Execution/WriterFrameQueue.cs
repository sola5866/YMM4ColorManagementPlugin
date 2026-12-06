using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    /// <summary>固定数の CPU フレームバッファーと、フレームを順番に処理する一つのワーカーを所有します。</summary>
    internal sealed class WriterFrameQueue : IDisposable
    {
        internal const int DefaultDepth = 2;
        private static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(10);
        private readonly BlockingCollection<Slot> available;
        private readonly BlockingCollection<Item> pending;
        private readonly CancellationTokenSource cancellation = new();
        private readonly Task worker;
        private readonly Action<Half[], Item> process;
        private readonly TimeSpan shutdownTimeout;
        private ExceptionDispatchInfo? failure;
        private int completed, disposed, resourcesDisposed, waitTimedOut;
        internal sealed class Slot(int index, int elements)
        {
            internal readonly int Index = index;
            internal readonly Half[] Pixels = new Half[elements];
            internal int State;
        }
        internal sealed record Item(Slot Slot, long Sequence, object State);
        internal sealed class SlotHandle
        {
            private readonly WriterFrameQueue owner;
            private Slot? slot;
            internal SlotHandle(WriterFrameQueue owner, Slot slot)
            {
                this.owner = owner;
                this.slot = slot;
            }
            internal Half[] Pixels => (slot ?? throw new ObjectDisposedException(nameof(SlotHandle))).Pixels;
            internal Slot TakeForQueue()
            {
                var value = Interlocked.Exchange(ref slot, null) ?? throw new InvalidOperationException("Frame slot was already submitted or returned.");
                if (Interlocked.CompareExchange(ref value.State, 2, 1) != 1)
                {
                    throw new InvalidOperationException("Frame slot is not rented.");
                }

                return value;
            }
            internal void Return()
            {
                var value = Interlocked.Exchange(ref slot, null);
                if (value is not null)
                {
                    owner.ReturnRented(value);
                }
            }
        }
        internal WriterFrameQueue(int depth, int elements, Action<Half[], Item> process, TimeSpan? shutdownTimeout = null)
        {
            if (depth is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(depth));
            }

            if (elements < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(elements));
            }

            this.process = process;
            this.shutdownTimeout = shutdownTimeout ?? DefaultShutdownTimeout;
            if (this.shutdownTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(shutdownTimeout));
            }

            available = new(new ConcurrentQueue<Slot>());
            pending = new(new ConcurrentQueue<Item>(), depth);
            for (int i = 0; i < depth; i++)
            {
                available.Add(new(i, elements));
            }

            worker = Task.Factory.StartNew(WorkerLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        internal SlotHandle Rent()
        {
            ThrowIfFaulted();
            while (!cancellation.IsCancellationRequested)
            {
                if (available.TryTake(out var slot, 50))
                {
                    if (Interlocked.CompareExchange(ref slot.State, 1, 0) != 0)
                    {
                        throw new InvalidOperationException("Frame slot was not free.");
                    }

                    return new(this, slot);
                }
                ThrowIfFaulted();
            }
            ThrowIfFaulted();
            throw new OperationCanceledException(cancellation.Token);
        }
        internal void Submit(SlotHandle handle, long sequence, object state)
        {
            ThrowIfFaulted();
            var slot = handle.TakeForQueue();
            var item = new Item(slot, sequence, state);
            try
            {
                pending.Add(item, cancellation.Token);
            }
            catch { DisposeState(item); ReturnQueued(slot); ThrowIfFaulted(); throw; }
            ThrowIfFaulted();
        }
        private void WorkerLoop()
        {
            try
            {
                foreach (var item in pending.GetConsumingEnumerable(cancellation.Token))
                {
                    var slot = item.Slot;
                    if (Interlocked.CompareExchange(ref slot.State, 3, 2) != 2)
                    {
                        throw new InvalidOperationException("Queued frame slot state is invalid.");
                    }

                    try
                    {
                        process(slot.Pixels, item);
                    }
                    finally { DisposeState(item); ReturnProcessing(slot); }
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); cancellation.Cancel(); }
            finally
            {
                while (pending.TryTake(out var item))
                {
                    try
                    {
                        DisposeState(item);
                        ReturnQueued(item.Slot);
                    }
                    catch { }
                }
            }
        }
        private static void DisposeState(Item item)
        {
            if (item.State is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        private void ReturnRented(Slot slot)
        {
            if (Interlocked.CompareExchange(ref slot.State, 0, 1) != 1)
            {
                throw new InvalidOperationException("Rented frame slot state is invalid.");
            }

            available.Add(slot);
        }
        private void ReturnQueued(Slot slot)
        {
            if (Interlocked.CompareExchange(ref slot.State, 0, 2) != 2)
            {
                throw new InvalidOperationException("Queued frame slot state is invalid.");
            }

            available.Add(slot);
        }
        private void ReturnProcessing(Slot slot)
        {
            if (Interlocked.CompareExchange(ref slot.State, 0, 3) != 3)
            {
                throw new InvalidOperationException("Processing frame slot state is invalid.");
            }

            available.Add(slot);
        }
        internal void CompleteAndWait()
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
            {
                pending.CompleteAdding();
            }

            WaitForWorker();
            ThrowIfFaulted();
        }
        internal void CancelAndWait()
        {
            cancellation.Cancel();
            pending.CompleteAdding();
            try
            {
                WaitForWorker();
            }
            catch (Exception ex) when (ex is not TimeoutException) { }
        }
        internal void ThrowIfFaulted() => Volatile.Read(ref failure)?.Throw();
        internal Task Completion => worker;
        internal int AvailableCount => available.Count;
        internal int PendingCount => pending.Count;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            if (Volatile.Read(ref waitTimedOut) != 0 && !worker.IsCompleted)
            {
                _ = worker.ContinueWith(_ => DisposeResources(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new TimeoutException($"Writer frame queue did not stop within {shutdownTimeout}.");
            }
            try
            {
                CancelAndWait();
            }
            catch (TimeoutException)
            {
                _ = worker.ContinueWith(_ => DisposeResources(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            DisposeResources();
        }
        private void WaitForWorker()
        {
            try
            {
                worker.WaitAsync(shutdownTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                Volatile.Write(ref waitTimedOut, 1);
                throw new TimeoutException($"Writer frame queue did not stop within {shutdownTimeout}.", ex);
            }
        }
        private void DisposeResources()
        {
            if (Interlocked.Exchange(ref resourcesDisposed, 1) != 0)
            {
                return;
            }

            pending.Dispose();
            available.Dispose();
            cancellation.Dispose();
        }
    }
}
