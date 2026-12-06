using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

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
        internal ID3D11Device Device { get; private set; } = null!;
        internal ID3D11DeviceContext Context { get; private set; } = null!;
        internal ID3D11Multithread Protection { get; private set; } = null!;
        internal ID3D11Device5? FenceDevice
        {
            get; private set;
        }
        internal ID3D11DeviceContext4? FenceContext
        {
            get; private set;
        }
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
                Device = device.QueryInterface<ID3D11Device>();
                Context = Device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                Protection = Context.QueryInterface<ID3D11Multithread>();
                try
                {
                    FenceDevice = Device.QueryInterface<ID3D11Device5>();
                    FenceContext = Context.QueryInterface<ID3D11DeviceContext4>();
                }
                catch (Exception error) when (error is not OutOfMemoryException && !Device.DeviceRemovedReason.Failure)
                {
                    FenceContext?.Dispose();
                    FenceContext = null;
                    FenceDevice?.Dispose();
                    FenceDevice = null;
                }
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
            Free(FenceContext);
            Free(FenceDevice);
            Free(Protection);
            Free(Context);
            Free(Device);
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
            Release();
        }
    }
}
