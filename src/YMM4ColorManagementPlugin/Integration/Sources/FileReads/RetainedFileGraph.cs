using System.IO;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;

namespace YMM4ColorManagementPlugin.Integration.Sources.FileReads
{
    internal sealed class RetainedFileGraph(FrameImageHold storage, ColorGraphInfo info, FrameBounds bounds) : IDisposable
    {
        internal ColorStatus Use(ColorGraphicsSession session, ColorOutputAction action)
        {
            using var hold = storage.Retain();
            return FileGraphBorrow.Use(session, hold, info, action, bounds, canRetainForBrush: true);
        }

        public void Dispose() => storage.Dispose();

        internal static ColorResult<RetainedFileGraph> TryRetain(ColorGraphicsSession session, IGpuRgbRead? read,
            SourceReadRequest request, ColorUpdateId update)
        {
            IRetainedFileRgbBitmap? retained = null;
            ID2D1Image? image = null;
            try
            {
                if (read is not IRetainableFileRgbRead retainable)
                {
                    return ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.Unsupported);
                }

                retained = retainable.RetainBitmap();
                var bitmap = retained.Bitmap;
                var format = bitmap.PixelFormat.Format switch
                {
                    Format.R32G32B32A32_Float => PixelFormat.Rgba32Float,
                    Format.R16G16B16A16_Float => PixelFormat.Rgba16Float,
                    Format.B8G8R8A8_UNorm => PixelFormat.Bgra8Unorm,
                    _ => (PixelFormat?)null,
                };
                if (format is not { } storage || request.Precision == SourcePrecision.Rgba32Float && storage != PixelFormat.Rgba32Float)
                {
                    return ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.Unsupported);
                }

                var color = retainable.Origin == ColorOrigin.Unknown ? null : PublicRgbDescription.TryDescribe(read.Color);
                var origin = color is null ? ColorOrigin.Unknown : retainable.Origin;
                var alpha = bitmap.PixelFormat.AlphaMode == Vortice.DCommon.AlphaMode.Ignore
                    ? AlphaMode.Opaque : AlphaMode.Premultiplied;
                var bounds = session.DeviceContext.GetImageLocalBounds(bitmap);
                bitmap.GetDpi(out float dpiX, out float dpiY);
                image = bitmap.QueryInterface<ID2D1Image>();
                var owned = new FrameImageHold(image, [], retained);
                var info = new ColorImageInfo(color is null ? null : new RgbFrameColor(color), origin, alpha,
                    storage switch
                    {
                        PixelFormat.Rgba32Float => DrawPrecision.Float32,
                        PixelFormat.Rgba16Float => DrawPrecision.Float16,
                        _ => null
                    }, new(dpiX, dpiY));
                var frame = new RetainedFileGraph(owned, new(info, update),
                    new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
                image = null;
                retained = null;
                return ColorResult<RetainedFileGraph>.Ok(frame);
            }
            catch (SharpGenException error)
            {
                return ColorResult<RetainedFileGraph>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                return ColorResult<RetainedFileGraph>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
            finally
            {
                try { image?.Dispose(); }
                finally { retained?.Dispose(); }
            }
        }

    }
}
