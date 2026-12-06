namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    // プロセス全体の上限を、プロバイダーや所有者の世代をまたいで共有する。
    // 隔離されたキャプチャーの予約は、プロバイダーが停止しただけでは返却しない。
    internal sealed class CompositeSnapshotBudget
    {
        internal static CompositeSnapshotBudget Process { get; } = new();
        internal const int MaximumReaders = 16, MaximumCaptures = 2;
        private readonly object gate = new();
        private int readers, captures;
        private long bytes;
        private CompositeSnapshotBudget()
        {
        }
        internal (int Readers, int Captures, long Bytes) Usage
        {
            get
            {
                lock (gate)
                {
                    return (readers, captures, bytes);
                }
            }
        }

        internal bool TryRegisterReader(out IDisposable? registration) => TryReserve(0, 0, 1, out registration);
        internal bool TryReserve(long bytes, bool capture, out IDisposable? reservation) =>
            TryReserve(bytes, capture ? 1 : 0, 0, out reservation);

        private bool TryReserve(long size, int captureCount, int readerCount, out IDisposable? reservation)
        {
            reservation = null;
            if (size < 0)
            {
                return false;
            }

            var lease = new Reservation(this, size, captureCount, readerCount);
            lock (gate)
            {
                if (captures + captureCount > MaximumCaptures || readers + readerCount > MaximumReaders)
                {
                    return false;
                }

                bytes = checked(bytes + size);
                captures += captureCount;
                readers += readerCount;
            }
            reservation = lease;
            return true;
        }

        private void Return(long size, int captureCount, int readerCount)
        {
            lock (gate)
            {
                bytes -= size;
                captures -= captureCount;
                readers -= readerCount;
            }
        }
        private sealed class Reservation(CompositeSnapshotBudget owner, long bytes, int captures, int readers) : IDisposable
        {
            private CompositeSnapshotBudget? budget = owner;
            public void Dispose() => Interlocked.Exchange(ref budget, null)?.Return(bytes, captures, readers);
        }
    }

}
