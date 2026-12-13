namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory
{
    // FFmpeg のネイティブ資源確保やドライバーの失敗にも、この終了区分を使う。
    internal sealed class InputMemoryLimitException(string reason, Exception? inner = null) : NotSupportedException("resource-limit:" + reason, inner);

    internal sealed class InputMemoryShare : IDisposable
    {
        private sealed class State(InputMemoryAllocation allocation)
        {
            internal readonly object Gate = new();
            internal readonly InputMemoryAllocation Allocation = allocation;
            internal int References = 1;
        }
        private State? state;
        private InputMemoryShare(State current) => state = current;
        internal static InputMemoryShare? Own(InputMemoryAllocation? allocation)
        {
            if (allocation is null)
            {
                return null;
            }

            try
            {
                return new(new(allocation));
            }
            catch { allocation.Dispose(); throw; }
        }
        internal InputMemoryShare Share()
        {
            var current = state ?? throw new ObjectDisposedException(nameof(InputMemoryShare));
            lock (current.Gate)
            {
                if (current.References == 0)
                {
                    throw new ObjectDisposedException(nameof(InputMemoryShare));
                }

                var share = new InputMemoryShare(current);
                current.References = checked(current.References + 1);
                return share;
            }
        }
        internal void Commit()
        {
            var current = state ?? throw new ObjectDisposedException(nameof(InputMemoryShare));
            lock (current.Gate)
            {
                current.Allocation.Commit();
            }
        }
        internal void Isolate()
        {
            var current = state;
            if (current is not null)
            {
                lock (current.Gate)
                {
                    current.Allocation.Isolate();
                }
            }
        }
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref state, null);
            if (current is not null)
            {
                lock (current.Gate)
                {
                    if (--current.References == 0)
                    {
                        current.Allocation.Dispose();
                    }
                }
            }
        }
    }
}
