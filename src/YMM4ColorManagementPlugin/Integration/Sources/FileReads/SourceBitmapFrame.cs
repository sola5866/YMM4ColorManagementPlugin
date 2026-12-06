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
    internal static class SourceBitmapFrame
    {
        internal static ColorResult<FrameLease> TryRetain(ColorGraphicsSession session, IGpuRgbRead? read,
            SourceReadRequest request, ColorUpdateId update)
        {
            IRetainedFileRgbBitmap? retained = null;
            ID2D1Image? image = null;
            try
            {
                if (read is not IRetainableFileRgbRead retainable)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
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
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported);
                }

                var color = retainable.Origin == ColorOrigin.Unknown ? null : PublicRgbDescription.TryDescribe(read.Color);
                var origin = color is null ? ColorOrigin.Unknown : retainable.Origin;
                var alpha = bitmap.PixelFormat.AlphaMode == Vortice.DCommon.AlphaMode.Ignore
                    ? AlphaMode.Opaque : AlphaMode.Premultiplied;
                var bounds = session.DeviceContext.GetImageLocalBounds(bitmap);
                bitmap.GetDpi(out float dpiX, out float dpiY);
                var description = new PixelImageDescription(storage, alpha,
                    new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom), ImageTransport.MaterializedSurface,
                    storage == PixelFormat.Rgba32Float ? DrawPrecision.Float32 : DrawPrecision.Float16, storage, dpiX, dpiY);
                image = bitmap.QueryInterface<ID2D1Image>();
                var frame = new FrameLease(session, new(image, [], retained), description, color, origin, update, null);
                image = null;
                retained = null;
                return ColorResult<FrameLease>.Ok(frame);
            }
            catch (SharpGenException error)
            {
                return ColorResult<FrameLease>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
            catch (Exception error) when (error is NotSupportedException or InvalidDataException)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, error.Message);
            }
            finally
            {
                try { image?.Dispose(); }
                finally { retained?.Dispose(); }
            }
        }

    }
}
