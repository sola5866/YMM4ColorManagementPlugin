using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
using NativeAlpha = Vortice.DCommon.AlphaMode;
using NativeFormat = Vortice.DCommon.PixelFormat;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal static class PublicBitmapReadback
    {
        internal static ColorManagedBitmap Copy(ID2D1DeviceContext context, FrameLease lease, ColorConversionPlan output)
        {
            var frame = lease.Frame;
            var image = lease.GetImage();
            var view = frame.Pixels;
            var bounds = view.Description.DrawingBounds;
            var (dpiX, dpiY) = (view.Description.DpiX, view.Description.DpiY);
            var (scaleX, scaleY) = (dpiX / 96, dpiY / 96);
            using var bitmap = image.QueryInterfaceOrNull<ID2D1Bitmap1>();
            var geometry = bitmap is null ? new FrameRasterGeometry(bounds,
                new(bounds.Left * scaleX, bounds.Top * scaleY, bounds.Right * scaleX, bounds.Bottom * scaleY)) : null;
            int width = bitmap?.PixelSize.Width ?? geometry!.StorageWidth;
            int height = bitmap?.PixelSize.Height ?? geometry!.StorageHeight;
            var size = new SizeI(width, height);
            int pixelBytes = output.PixelFormat switch
            {
                PixelFormat.Bgra8Unorm => 4,
                PixelFormat.Rgba16Float => 8,
                PixelFormat.Rgba32Float => 16,
                _ => throw new ArgumentOutOfRangeException(nameof(output)),
            };
            int rowBytes = checked(width * pixelBytes);
            var pixels = new byte[checked(rowBytes * height)];
            using var device = context.Device;
            using var render = device.CreateDeviceContext();
            render.SetDpi(dpiX, dpiY);
            var format = new NativeFormat(Format.R32G32B32A32_Float, NativeAlpha.Premultiplied);
            var cpuRead = BitmapOptions.CpuRead | BitmapOptions.CannotDraw;
            using var buffer = render.CreateBitmap(size, new BitmapProperties1(format, dpiX, dpiY, cpuRead));
            if (bitmap is not null && bitmap.PixelSize == size)
            {
                buffer.CopyFromBitmap(bitmap).CheckError();
            }
            else
            {
                using var target = render.CreateBitmap(size, new BitmapProperties1(format, dpiX, dpiY, BitmapOptions.Target));
                render.Target = target;
                render.Transform = Matrix3x2.CreateTranslation(-geometry!.RasterBounds.Left / scaleX, -geometry.RasterBounds.Top / scaleY);
                render.BeginDraw();
                try
                {
                    render.Clear(new Color4());
                    render.DrawImage(image, Vortice.Direct2D1.InterpolationMode.NearestNeighbor, CompositeMode.SourceCopy);
                }
                finally
                {
                    try { render.EndDraw().CheckError(); }
                    finally { render.Target = null; }
                }

                buffer.CopyFromBitmap(target).CheckError();
            }

            var mapped = buffer.Map(MapOptions.Read);
            try
            {
                var row = new float[checked(width * 4)];
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(mapped.Bits + checked(y * (int)mapped.Pitch), row, 0, row.Length);
                    WriteRow(row, pixels.AsSpan(y * rowBytes, rowBytes), pixelBytes, output);
                }
            }
            finally { buffer.Unmap(); }

            var description = new PixelImageDescription(output.PixelFormat, output.AlphaMode, bounds,
                ImageTransport.MaterializedSurface, DrawPrecision.Float32, output.PixelFormat, dpiX, dpiY);
            var native = output.PixelFormat == PixelFormat.Bgra8Unorm && output.AlphaMode != AlphaMode.Straight
                ? CreateReadableBgra8(render, size, output.AlphaMode, pixels, rowBytes, dpiX, dpiY) : null;
            return new(pixels, native, width, height, rowBytes, description, output.Target, frame.UpdateId);
        }

        private static void WriteRow(ReadOnlySpan<float> input, Span<byte> result, int pixelBytes, ColorConversionPlan output)
        {
            for (int pixel = 0; pixel < input.Length / 4; pixel++)
            {
                int sample = pixel * 4;
                var destination = result.Slice(pixel * pixelBytes, pixelBytes);
                double red = input[sample];
                double green = input[sample + 1];
                double blue = input[sample + 2];
                double coverage = output.AlphaMode == AlphaMode.Opaque ? 1 : input[sample + 3];
                if (output.PixelFormat == PixelFormat.Bgra8Unorm)
                {
                    destination[0] = Quantize(blue);
                    destination[1] = Quantize(green);
                    destination[2] = Quantize(red);
                    destination[3] = Quantize(coverage);
                }
                else if (output.PixelFormat == PixelFormat.Rgba16Float)
                {
                    WriteHalf(destination, red);
                    WriteHalf(destination[2..], green);
                    WriteHalf(destination[4..], blue);
                    WriteHalf(destination[6..], coverage);
                }
                else
                {
                    WriteFloat(destination, red);
                    WriteFloat(destination[4..], green);
                    WriteFloat(destination[8..], blue);
                    WriteFloat(destination[12..], coverage);
                }
            }
        }

        private static ID2D1Bitmap1 CreateReadableBgra8(ID2D1DeviceContext render, SizeI size, AlphaMode alpha, byte[] data,
            int stride, float dpiX, float dpiY)
        {
            var format = new NativeFormat(Format.B8G8R8A8_UNorm,
                alpha == AlphaMode.Opaque ? NativeAlpha.Ignore : NativeAlpha.Premultiplied);
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                using var upload = render.CreateBitmap(size, pin.AddrOfPinnedObject(), stride, new BitmapProperties1(format, dpiX, dpiY));
                var read = render.CreateBitmap(size, new BitmapProperties1(format, dpiX, dpiY, BitmapOptions.CpuRead | BitmapOptions.CannotDraw));
                try
                {
                    read.CopyFromBitmap(upload).CheckError();
                    return read;
                }
                catch
                {
                    read.Dispose();
                    throw;
                }
            }
            finally { pin.Free(); }
        }

        private static byte Quantize(double value) => (byte)Math.Floor(Math.Clamp(value, 0, 1) * 255 + .5);
        private static void WriteFloat(Span<byte> buffer, double value)
            => BinaryPrimitives.WriteSingleLittleEndian(buffer, (float)Math.Clamp(value, -float.MaxValue, float.MaxValue));
        private static void WriteHalf(Span<byte> buffer, double value)
            => BinaryPrimitives.WriteHalfLittleEndian(buffer, (Half)Math.Clamp(value, -65504, 65504));
    }
}
