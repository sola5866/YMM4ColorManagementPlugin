// デバイスの切替時にプールの旧参照を外す。発行済みコピーの独立参照はコピー完了まで有効。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    internal sealed class FfmpegD3D11VaCopyDeviceResourcePool : IDisposable
    {
        private readonly object gate = new();
        private readonly InputMemoryHost? memoryHost;
        private Task cleanup = Task.CompletedTask;
        internal FfmpegD3D11VaCopyDeviceResourcePool(InputMemoryHost? memoryHost = null)
        {
            this.memoryHost = memoryHost;
        }
        internal Task Completion
        {
            get
            {
                lock (gate)
                {
                    return cleanup;
                }
            }
        }
        internal void TrackCleanup(Task completion)
        {
            lock (gate)
            {
                cleanup = cleanup.IsCompletedSuccessfully ? completion : Task.WhenAll(cleanup, completion);
            }
        }
        private FfmpegD3D11VaCopyDeviceResources? current;
        private bool closed;
        internal long GetOptionalCacheBytes(InputGpuMemoryBudget budget)
        {
            FfmpegD3D11VaCopyDeviceResources held;
            lock (gate)
            {
                if (closed || current is null)
                {
                    return 0;
                }

                held = current.Acquire(current.Device);
            }
            try
            {
                return budget.GetOptionalCacheBytes(held.Device);
            }
            finally { held.Release(); }
        }
        internal FfmpegD3D11VaCopyDeviceResources Acquire(ID3D11Device device)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (current is not null && current.Device.NativePointer != device.NativePointer)
                {
                    var old = current;
                    current = null;
                    old.Dispose();
                }
                current ??= new(device, memoryHost);
                return current.Acquire(device);
            }
        }
        public void Dispose()
        {
            FfmpegD3D11VaCopyDeviceResources? old;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                old = current;
                current = null;
            }
            old?.Dispose();
        }
    }
}
