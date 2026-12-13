using System.Collections.Concurrent;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Frames
{
    internal readonly record struct PackedFrame(long Sequence, long RepeatCount, int ValidByteCount, byte[] OwnedBuffer);

    /// <summary>ジョブ内の読み戻しと送信だけで共有する配列を、最初の投入前に確保します。</summary>
    internal sealed class PackedFramePool : IDisposable
    {
        private readonly BlockingCollection<byte[]> available;
        private int disposed;
        internal int AvailableCount => available.Count;
        internal int Depth { get; }

        internal PackedFramePool(int depth, int byteCount, Func<int, byte[]> allocate)
        {
            if (depth is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(depth));
            }

            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteCount);
            Depth = depth;
            available = [with(depth)];
            try
            {
                for (int i = 0; i < depth; i++)
                {
                    byte[] buffer;
                    try
                    {
                        buffer = allocate(byteCount);
                    }
                    catch (InsufficientMemoryException error)
                    {
                        throw new FrameSlotCapacityException("CPU packed output", i, error);
                    }

                    if (buffer.Length != byteCount)
                    {
                        throw new InvalidDataException("Packed frame allocation size mismatch.");
                    }

                    available.Add(buffer);
                }
            }
            catch (Exception error)
            {
                try { Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        internal byte[] Rent(CancellationToken token) => available.Take(token);

        internal void Return(byte[] buffer)
        {
            if (!available.TryAdd(buffer))
            {
                throw new InvalidOperationException("Packed frame pool is already full.");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            List<Exception>? failures = null;
            while (available.TryTake(out var bytes))
            {
                try { WriterMemoryServices.ReleaseArray(bytes); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }

            available.Dispose();
            if (failures is not null)
            {
                throw new AggregateException("Packed output buffer cleanup failed.", failures);
            }
        }
    }
}
