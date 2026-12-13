using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>標準 Update の一回の発行だけを受け取り、時刻と画像を照合して同じ画素を貸し出します。</summary>
    internal sealed class VideoRgbPublisher(ID2D1DeviceContext context, IVideoColorSource source)
        : IColorManagedVideoFileRgbPublisher
    {
        public IColorManagedVideoFileRgbUpdate BeginUpdate(TimeSpan sourceTime) => new Update(context, source, sourceTime, false);
        public IColorManagedVideoFileRgbUpdate BeginColorUpdate(TimeSpan sourceTime) => new Update(context, source, sourceTime, true);
        public void Dispose() { }

        private sealed class Update : IColorManagedVideoFileRgbUpdate
        {
            private readonly ID2D1DeviceContext context;
            private readonly TimeSpan sourceTime;
            private readonly IDisposable observation;
            private readonly int thread = Environment.CurrentManagedThreadId;
            private IVideoRgbLease? frame;
            private bool published, acquired, disposed;

            internal Update(ID2D1DeviceContext context, IVideoColorSource source, TimeSpan sourceTime, bool sourceRgb)
            {
                this.context = context;
                this.sourceTime = sourceTime;
                try
                {
                    observation = source.ObserveUpdate(sourceRgb, Publish)
                        ?? throw new InvalidOperationException("The video update observation is missing.");
                }
                catch
                {
                    frame?.Dispose();
                    throw;
                }
            }

            private void Publish(TimeSpan time, IVideoRgbLease? owned)
            {
                if (thread != Environment.CurrentManagedThreadId || disposed || published || time != sourceTime || observation is null)
                {
                    owned?.Dispose();
                    throw new InvalidOperationException("Unexpected or repeated video publication.");
                }

                frame = owned;
                published = true;
            }

            public IGpuRgbRead? Acquire()
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!published || acquired)
                {
                    throw new InvalidOperationException("The video source did not publish the requested update.");
                }

                acquired = true;
                if (frame is not { } current)
                {
                    return null;
                }

                var color = SourceRgbDescriptionResolver.CreateVideo(current.Primaries, current.Transfer).Resolved
                    ?? throw new InvalidDataException("The video source color is unresolved.");
                var bitmap = current.Bitmap;
                using var device = context.Device;
                using var native = device.QueryInterface<ID2D1Device2>();
                using var dxgi = native.DxgiDevice;
                using var surface = bitmap.Surface;
                using var actual = surface.GetDevice<Vortice.DXGI.IDXGIDevice>();
                using var expected = dxgi.QueryInterface<Vortice.DXGI.IDXGIDevice>();
                using var profile = bitmap.ColorContext;
                if (actual.NativePointer != expected.NativePointer || bitmap.NativePointer == 0 || profile is not null
                    || (bitmap.Options & BitmapOptions.CannotDraw) != 0
                    || bitmap.PixelFormat.Format != Vortice.DXGI.Format.R32G32B32A32_Float
                    || bitmap.PixelFormat.AlphaMode != Vortice.DCommon.AlphaMode.Premultiplied)
                {
                    throw new InvalidDataException("The video source supplied an incompatible RGB surface.");
                }

                var own = new Retention(current, bitmap);
                var read = new DirectXFileBitmapRead(context, color, own, own.Retain, current.Origin);
                frame = null;
                return read;
            }

            public void Dispose()
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                try { observation.Dispose(); }
                finally { frame?.Dispose(); }
            }
        }

        private sealed class Retention(IVideoRgbLease owner, ID2D1Bitmap1 bitmap) : IRetainedFileRgbBitmap
        {
            public ID2D1Bitmap1 Bitmap => bitmap;
            internal IRetainedFileRgbBitmap Retain()
            {
                var clone = owner.Retain();
                try
                {
                    var retained = clone.Bitmap;
                    if (retained.NativePointer != bitmap.NativePointer || retained.NativePointer == 0)
                    {
                        throw new InvalidDataException("The video source retained a different bitmap.");
                    }

                    return new Retention(clone, retained);
                }
                catch
                {
                    clone.Dispose();
                    throw;
                }
            }

            public void Dispose() => owner.Dispose();
            public void Abandon() => owner.Abandon();
        }
    }
}
