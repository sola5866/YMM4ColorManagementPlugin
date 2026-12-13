using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // コピー処理の所有者と処理中のコマンドが、それぞれ一つの参照を保持する。
    // 所有者を閉じても、処理中のコマンドが参照するハンドルは有効。
    internal sealed class FfmpegD3D11VaCopyDeviceResources : IDisposable
    {
        private static long deviceResourceSetsCreated, deviceResourceReuses;
        internal static long DeviceResourceSetsCreated => Interlocked.Read(ref deviceResourceSetsCreated);
        internal static long DeviceResourceReuses => Interlocked.Read(ref deviceResourceReuses);
        private readonly object gate = new();
        private int references = 1;
        private bool closed;
        private readonly FfmpegD3D11CopySurfacePool? surfaces;
        internal D3D11PendingCanonicalCompletion.DeviceResources Queue { get; } = null!;
        internal ID3D11Device Device => Queue.Device;
        internal bool Released
        {
            get
            {
                lock (gate)
                {
                    return references == 0;
                }
            }
        }
        internal InputGpuMemoryBudget? Capacity
        {
            get;
        }
        internal FfmpegD3D11VaCopyDeviceResources(ID3D11Device device, InputMemoryHost? memoryHost = null)
        {
            try
            {
                Capacity = memoryHost is null ? null : InputResourceMemory.For(device, host: memoryHost);
                Queue = D3D11PendingCanonicalCompletion.DeviceResources.Rent(device);
                surfaces = new(Device, Capacity);
                Interlocked.Increment(ref deviceResourceSetsCreated);
            }
            catch (Exception original)
            {
                try
                {
                    Release();
                }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }
        internal FfmpegD3D11VaCopyDeviceResources Acquire(ID3D11Device expected)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed || references == 0, this);
                if (expected.NativePointer == 0 || expected.NativePointer != Device.NativePointer)
                {
                    throw new InvalidOperationException("GPU completion device changed.");
                }

                checked
                {
                    references++;
                }
                Interlocked.Increment(ref deviceResourceReuses);
                return this;
            }
        }

        internal (ID3D11Texture2D Texture, InputMemoryShare Memory, DecodedGpuSurfaceViews Views) AcquireCopySurface(
            Format format, int width, int height) => surfaces!.Acquire(format, width, height);
        internal void Release()
        {
            lock (gate)
            {
                if (references <= 0)
                {
                    throw new InvalidOperationException("GPU completion handle reference underflow.");
                }

                if (--references != 0)
                {
                    return;
                }
            }
            List<Exception>? errors = null;
            void Free(IDisposable? value)
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception e) { (errors ??= []).Add(e); }
            }
            Free(surfaces);
            try { Queue?.Release(); }
            catch (Exception error) { (errors ??= []).Add(error); }
            if (errors is not null)
            {
                throw new AggregateException("GPU completion device cleanup failed.", errors);
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
            }
            try { surfaces?.Dispose(); }
            finally { Release(); }
        }
    }
}
