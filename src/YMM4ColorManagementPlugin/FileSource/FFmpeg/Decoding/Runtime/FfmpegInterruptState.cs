// FFmpegの読み込みを中断するための状態とコールバックを管理する。
using FFmpeg.AutoGen;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime
{
    internal sealed unsafe class FfmpegInterruptState : IDisposable
    {
        private static readonly AVIOInterruptCB_callback CallbackInstance = Interrupt;
        private readonly CancellationToken shutdownToken;
        private GCHandle handle;
        private CancellationToken requestToken;
        private long deadlineTimestamp;
        private int disposed;

        internal FfmpegInterruptState(CancellationToken shutdownToken)
        {
            this.shutdownToken = shutdownToken;
            handle = GCHandle.Alloc(this, GCHandleType.Normal);
        }

        internal AVIOInterruptCB_callback Callback => CallbackInstance;
        internal void* Opaque => handle.IsAllocated ? GCHandle.ToIntPtr(handle).ToPointer() : null;

        internal void BeginRequest(CancellationToken token, TimeSpan timeout)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            requestToken = token;
            var timeoutTicks = checked((long)Math.Ceiling(timeout.TotalSeconds * Stopwatch.Frequency));
            Volatile.Write(ref deadlineTimestamp, checked(Stopwatch.GetTimestamp() + timeoutTicks));
        }

        internal void EndRequest()
        {
            Volatile.Write(ref deadlineTimestamp, 0);
            requestToken = default;
        }

        internal bool ShouldInterrupt()
        {
            if (shutdownToken.IsCancellationRequested || requestToken.IsCancellationRequested)
            {
                return true;
            }

            var deadline = Volatile.Read(ref deadlineTimestamp);
            return deadline != 0 && Stopwatch.GetTimestamp() >= deadline;
        }

        internal int InvokeCallbackForTests() => CallbackInstance(Opaque);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            if (handle.IsAllocated)
            {
                handle.Free();
            }
        }

        private static int Interrupt(void* opaque)
        {
            try
            {
                if (opaque is null)
                {
                    return 1;
                }

                var handle = GCHandle.FromIntPtr((nint)opaque);
                return handle.Target is FfmpegInterruptState state && !state.ShouldInterrupt() ? 0 : 1;
            }
            catch
            {
                return 1;
            }
        }
    }
}
