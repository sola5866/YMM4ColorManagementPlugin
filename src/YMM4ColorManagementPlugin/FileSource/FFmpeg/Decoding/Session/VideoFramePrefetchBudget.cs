namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    // 管理側でメモリの受付を判断する。Gate を保持する間はネイティブ呼び出し、セッションのコールバック、待機を行わない。
    // フレームの借用がデコーダーの終了後も続く場合は、対応する予約を保持する。
    internal static class VideoFramePrefetchBudget
    {
        // 4K、1 画素 8 バイトを想定し、ソースごとに使用中の一枚と準備済みの三枚を許容する。
        internal const long SourceByteLimit = 256L * 1024 * 1024;
        internal const long ProcessByteLimit = 512L * 1024 * 1024;
        private static readonly object Gate = new();
        private static long bytes;
        private static readonly Dictionary<long, long> adapterBytes = new();
        private static int required, speculative;

        internal static (long Bytes, int Required, int Speculative) Capture()
        {
            lock (Gate)
            {
                return (bytes, required, speculative);
            }
        }

        internal static IDisposable EnterRequired()
        {
            lock (Gate)
            {
                required++;
            }

            return new RequiredWork();
        }

        internal static Reservation? TryBeginSpeculation()
        {
            lock (Gate)
            {
                if (required != 0 || speculative != 0)
                {
                    return null;
                }

                speculative++;
            }
            return new Reservation(() => { lock (Gate) { speculative--; } });
        }

        private sealed class RequiredWork : IDisposable
        {
            private bool disposed;
            public void Dispose()
            {
                lock (Gate)
                {
                    if (!disposed)
                    {
                        disposed = true;
                        required--;
                    }
                }
            }
        }

        internal sealed class Account
        {
            private long held;
            internal long Bytes
            {
                get
                {
                    lock (Gate)
                    {
                        return held;
                    }
                }
            }

            internal Reservation? TryReserve(long count, long sourceLimit = SourceByteLimit,
                long processLimit = ProcessByteLimit, long adapterLuid = 0)
            {
                lock (Gate)
                {
                    var adapterHeld = adapterBytes.GetValueOrDefault(adapterLuid);
                    if (count <= 0 || count > sourceLimit - held || count > processLimit - adapterHeld)
                    {
                        return null;
                    }

                    var result = new Reservation(() =>
                    {
                        lock (Gate)
                        {
                            held -= count;
                            bytes -= count;
                            var remaining = adapterBytes[adapterLuid] - count;
                            if (remaining == 0)
                            {
                                adapterBytes.Remove(adapterLuid);
                            }
                            else
                            {
                                adapterBytes[adapterLuid] = remaining;
                            }
                        }
                    }, count);
                    adapterBytes[adapterLuid] = checked(adapterHeld + count);
                    held += count;
                    bytes += count;
                    return result;
                }
            }
        }

        internal sealed class Reservation(Action release, long byteCount = 0) : IDisposable
        {
            internal long ByteCount => byteCount;
            private int references = 1, returned;
            internal IDisposable Retain()
            {
                Interlocked.Increment(ref references);
                return new ReturnOnce(Release);
            }
            private void Release()
            {
                if (Interlocked.Decrement(ref references) == 0)
                {
                    release();
                }
            }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref returned, 1) == 0)
                {
                    Release();
                }
            }
        }

        internal static IDisposable? RetainForPending(Reservation? memory, Reservation? admission)
        {
            if (memory is null)
            {
                return null;
            }

            var heldMemory = memory.Retain();
            if (admission is null)
            {
                return heldMemory;
            }
            var heldAdmission = admission.Retain();
            return new ReturnOnce(() => { try { heldMemory.Dispose(); } finally { heldAdmission.Dispose(); } });
        }

        private sealed class ReturnOnce(Action release) : IDisposable
        {
            private Action? release = release;
            public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
        }
    }
}
