using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory
{
    // 一つの実際のビットマップ割り当てと、その容量の予約を保持する。ネイティブの別名で予約を増やさない。
    // 完了を確認して破棄できるかは、使用する描画側またはプールが判定する。
    internal sealed class DirectXBitmapAllocation : IDisposable
    {
        internal static Action? BeforeAllocateForTests;
        private ID2D1Bitmap1? bitmap;
        private IResourceMemoryAllocation? memory;
        private bool isolated, closed;
        private readonly int width, height;
        private readonly Format format;
        private readonly BitmapOptions options;
        private readonly nint contextIdentity;
        private DirectXBitmapAllocation(ID2D1DeviceContext context, int width, int height, Format format, BitmapOptions options)
        {
            contextIdentity = context.NativePointer;
            this.width = width;
            this.height = height;
            this.format = format;
            this.options = options;
        }
        internal ID2D1Bitmap1 Bitmap => bitmap ?? throw new ObjectDisposedException(nameof(DirectXBitmapAllocation));
        internal static DirectXBitmapAllocation Create(ID2D1DeviceContext context, int width, int height, Format format,
            BitmapOptions options = BitmapOptions.Target, IGpuResourceMemoryBudget? capacity = null)
        {
            var owner = Reserve(context, width, height, format, options, capacity);
            try
            {
                owner.Allocate(context);
                return owner;
            }
            catch (Exception primary) { try { owner.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
        }
        internal static DirectXBitmapAllocation Reserve(ID2D1DeviceContext context, int width, int height, Format format,
            BitmapOptions options = BitmapOptions.Target, IGpuResourceMemoryBudget? capacity = null)
        {
            var bytes = DirectXResourceMemory.BitmapBytes(context, width, height, format);
            var budget = DirectXResourceMemory.For(context, capacity);
            var owner = new DirectXBitmapAllocation(context, width, height, format, options);
            var readback = (options & BitmapOptions.CpuRead) != 0;
            owner.memory = DirectXResourceMemory.Reserve(budget, readback ? 0 : bytes, readback ? bytes : 0, "bitmap:" + format);
            return owner;
        }
        internal void Allocate(ID2D1DeviceContext context)
        {
            ObjectDisposedException.ThrowIf(closed || isolated, this);
            if (bitmap is not null || context.NativePointer != contextIdentity)
            {
                throw new InvalidOperationException("bitmap-reservation-context-or-phase");
            }

            BeforeAllocateForTests?.Invoke();
            bitmap = context.CreateBitmap(new SizeI(width, height), new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(format, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, options));
            memory?.Commit();
        }
        internal void IsolateMemory() => memory?.Isolate();
        internal void Isolate()
        {
            if (isolated)
            {
                return;
            }

            IsolateMemory();
            if (bitmap is { NativePointer: not 0 })
            {
                NativeResourceIsolation.Retain([bitmap]);
            }

            bitmap = null;
            memory = null;
            isolated = true;
        }
        public void Dispose()
        {
            if (isolated || closed)
            {
                return;
            }

            try
            {
                bitmap?.Dispose();
            }
            catch (Exception primary) { try { Isolate(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
            bitmap = null;
            memory?.Dispose();
            memory = null;
            closed = true;
        }
    }
}
