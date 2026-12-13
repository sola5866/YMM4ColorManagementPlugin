using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;
using NativeAlpha = Vortice.DCommon.AlphaMode;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>グラフの評価と、グラフを経由できない生画素の移送を行います。</summary>
    internal static class PublicColorSurfaceRaster
    {
        internal static FrameImageHold Draw(ID2D1DeviceContext render, ID2D1Image image,
            ColorSurfaceDescription description, BitmapBackground background, Action? onUnprovenSubmission)
        {
            using var identity = new DirectXFrameIdentityOwner(render);
            using var marker = DirectXCompletionMarker.Acquire(identity, render);
            var target = Allocate(render, description, BitmapOptions.Target);
            bool began = false;
            try
            {
                var bounds = description.DrawingBounds;
                var black = background == BitmapBackground.StandardBlack;
                render.SetDpi(description.Dpi.X, description.Dpi.Y);
                render.Target = target.Image;
                render.BeginDraw();
                began = true;
                try
                {
                    render.Clear(black ? new Color4(0, 0, 0, 1) : new Color4());
                    var sourceArea = new RawRectF(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
                    render.DrawImage(image, Vector2.Zero, sourceArea, InterpolationMode.NearestNeighbor,
                        black ? CompositeMode.SourceOver : CompositeMode.SourceCopy);
                }
                finally
                {
                    try { render.EndDraw().CheckError(); }
                    finally { render.Target = null; }
                }

                // 更新可能な元グラフを借りている間に、今回の GPU 評価を退役させる。
                try
                {
                    DirectXFileBitmapRead.WaitForRead(marker, identity.Stamp);
                }
                catch (InvalidOperationException error)
                {
                    throw new SubmissionException(error);
                }
                return target;
            }
            catch
            {
                if (began)
                {
                    try
                    {
                        target.Isolate();
                        NativeResourceIsolation.Retain([image.QueryInterface<ID2D1Image>()]);
                    }
                    finally { onUnprovenSubmission?.Invoke(); }
                }
                else
                {
                    target.Dispose();
                }
                throw;
            }
        }

        internal sealed class SubmissionException(Exception error)
            : Exception("明示面化の GPU 評価が完了したことを確認できません。", error);

        internal static FrameImageHold Copy(ID2D1DeviceContext render, ID2D1Bitmap1 source, ColorSurfaceDescription description)
        {
            var copy = Allocate(render, description, BitmapOptions.None);
            try
            {
                ((ID2D1Bitmap1)copy.Image).CopyFromBitmap(source).CheckError();
                return copy;
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        internal static byte[] Read(ID2D1DeviceContext render, ID2D1Bitmap1 bitmap, out int rowBytes)
        {
            var size = bitmap.PixelSize;
            var format = bitmap.PixelFormat;
            rowBytes = checked(size.Width * (format.Format switch
            {
                Format.B8G8R8A8_UNorm => 4,
                Format.R16G16B16A16_Float => 8,
                Format.R32G32B32A32_Float => 16,
                _ => throw new NotSupportedException("この面の格納形式は読み戻せません。"),
            }));
            var bytes = new byte[checked(rowBytes * size.Height)];
            var stagingBytes = DirectXResourceMemory.BitmapBytes(render, size.Width, size.Height, format.Format);
            using var allocation = DirectXResourceMemory.Reserve(DirectXResourceMemory.For(render), 0, stagingBytes, "public-surface-readback");
            bitmap.GetDpi(out float dpiX, out float dpiY);
            using var read = render.CreateBitmap(size, new BitmapProperties1(format, dpiX, dpiY, BitmapOptions.CannotDraw | BitmapOptions.CpuRead));
            allocation?.Commit();
            read.CopyFromBitmap(bitmap).CheckError();
            var mapped = read.Map(MapOptions.Read);
            try
            {
                for (int y = 0; y < size.Height; y++)
                {
                    Marshal.Copy(mapped.Bits + checked(y * (int)mapped.Pitch), bytes, y * rowBytes, rowBytes);
                }
            }
            finally { read.Unmap(); }
            return bytes;
        }

        internal static float[] ReadRgba(ID2D1DeviceContext render, ID2D1Bitmap1 bitmap, ColorSurfaceDescription source,
            ColorSurfaceDescription destination)
        {
            var bytes = Read(render, bitmap, out int sourceStride);
            int sourcePixelBytes = sourceStride / source.Width;
            var pixels = new float[checked(destination.Width * destination.Height * 4)];
            bool sameGeometry = source.DrawingBounds == destination.DrawingBounds && source.Dpi == destination.Dpi;
            for (int y = 0; y < destination.Height; y++)
            {
                int sy = sameGeometry ? y : Sample(y, destination.DrawingBounds.Top, destination.Dpi.Y,
                    destination.DrawingBounds.Bottom, source.DrawingBounds.Top, source.DrawingBounds.Bottom, source.Dpi.Y);
                if ((uint)sy >= source.Height)
                {
                    continue;
                }
                for (int x = 0; x < destination.Width; x++)
                {
                    int sx = sameGeometry ? x : Sample(x, destination.DrawingBounds.Left, destination.Dpi.X,
                        destination.DrawingBounds.Right, source.DrawingBounds.Left, source.DrawingBounds.Right, source.Dpi.X);
                    if ((uint)sx < source.Width)
                    {
                        int offset = (y * destination.Width + x) * 4;
                        ReadPixel(bytes.AsSpan(sy * sourceStride + sx * sourcePixelBytes, sourcePixelBytes), source.Format,
                            pixels.AsSpan(offset, 4));
                        if (source.Alpha == AlphaMode.Opaque)
                        {
                            pixels[offset + 3] = 1;
                        }
                    }
                }
            }
            return pixels;
        }

        private static int Sample(int index, float destinationOrigin, float destinationDpi, float destinationEnd,
            float sourceOrigin, float sourceEnd, float sourceDpi)
        {
            double coordinate = destinationOrigin + (index + .5) * 96 / destinationDpi;
            return coordinate >= sourceOrigin && coordinate < Math.Min(destinationEnd, sourceEnd)
                ? (int)Math.Floor((coordinate - sourceOrigin) * sourceDpi / 96) : -1;
        }

        private static void ReadPixel(ReadOnlySpan<byte> source, PixelFormat format, Span<float> rgba)
        {
            if (format == PixelFormat.Bgra8Unorm)
            {
                rgba[0] = source[2] / 255f;
                rgba[1] = source[1] / 255f;
                rgba[2] = source[0] / 255f;
                rgba[3] = source[3] / 255f;
                return;
            }

            int bytesPerChannel = format == PixelFormat.Rgba16Float ? 2 : 4;
            for (int channel = 0; channel < 4; channel++)
            {
                var bytes = source[(channel * bytesPerChannel)..];
                rgba[channel] = bytesPerChannel == 2 ? (float)BinaryPrimitives.ReadHalfLittleEndian(bytes)
                    : BinaryPrimitives.ReadSingleLittleEndian(bytes);
            }
        }

        internal static unsafe FrameImageHold UploadRgba(ID2D1DeviceContext render, ReadOnlySpan<float> pixels,
            AlphaMode inputAlpha, ColorSurfaceDescription destination, BitmapBackground background)
        {
            int pixelBytes = destination.Format switch
            {
                PixelFormat.Bgra8Unorm => 4,
                PixelFormat.Rgba16Float => 8,
                PixelFormat.Rgba32Float => 16,
                _ => throw new ArgumentOutOfRangeException(nameof(destination)),
            };
            var packed = new byte[checked(destination.Width * destination.Height * pixelBytes)];
            bool premultipliedOutput = destination.Alpha == AlphaMode.Premultiplied || background == BitmapBackground.StandardBlack;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                var coverage = inputAlpha == AlphaMode.Opaque ? 1 : Math.Clamp(pixels[i + 3], 0, 1);
                var scale = inputAlpha == AlphaMode.Premultiplied && !premultipliedOutput ? (coverage > 0 ? 1 / coverage : 0) :
                    inputAlpha == AlphaMode.Straight && premultipliedOutput ? coverage : 1;
                var alpha = destination.Alpha == AlphaMode.Opaque ? 1 : coverage;
                WritePixel(packed.AsSpan(i / 4 * pixelBytes, pixelBytes), destination.Format,
                    pixels[i] * scale, pixels[i + 1] * scale, pixels[i + 2] * scale, alpha);
            }

            fixed (byte* data = packed)
            {
                return Allocate(render, destination, BitmapOptions.None, (nint)data, checked(destination.Width * pixelBytes));
            }
        }

        private static void WritePixel(Span<byte> destination, PixelFormat format, float red, float green, float blue, float alpha)
        {
            switch (format)
            {
                case PixelFormat.Bgra8Unorm:
                    destination[0] = Quantize(blue);
                    destination[1] = Quantize(green);
                    destination[2] = Quantize(red);
                    destination[3] = Quantize(alpha);
                    break;
                case PixelFormat.Rgba16Float:
                    BinaryPrimitives.WriteHalfLittleEndian(destination, ToHalf(red));
                    BinaryPrimitives.WriteHalfLittleEndian(destination[2..], ToHalf(green));
                    BinaryPrimitives.WriteHalfLittleEndian(destination[4..], ToHalf(blue));
                    BinaryPrimitives.WriteHalfLittleEndian(destination[6..], ToHalf(alpha));
                    break;
                case PixelFormat.Rgba32Float:
                    BinaryPrimitives.WriteSingleLittleEndian(destination, red);
                    BinaryPrimitives.WriteSingleLittleEndian(destination[4..], green);
                    BinaryPrimitives.WriteSingleLittleEndian(destination[8..], blue);
                    BinaryPrimitives.WriteSingleLittleEndian(destination[12..], alpha);
                    break;
            }

            static Half ToHalf(float value) => (Half)Math.Clamp(value, -65504, 65504);
            static byte Quantize(float value) => (byte)Math.Floor(Math.Clamp(value, 0, 1) * 255d + .5);
        }

        private static FrameImageHold Allocate(ID2D1DeviceContext render, ColorSurfaceDescription description,
            BitmapOptions options, nint data = 0, int stride = 0)
        {
            var format = description.Format switch
            {
                PixelFormat.Bgra8Unorm => Format.B8G8R8A8_UNorm,
                PixelFormat.Rgba16Float => Format.R16G16B16A16_Float,
                PixelFormat.Rgba32Float => Format.R32G32B32A32_Float,
                _ => throw new ArgumentOutOfRangeException(nameof(description)),
            };
            var alpha = description.Alpha == AlphaMode.Opaque ? NativeAlpha.Ignore : NativeAlpha.Premultiplied;
            var properties = new BitmapProperties1(new(format, alpha), description.Dpi.X, description.Dpi.Y, options);
            var bytes = DirectXResourceMemory.BitmapBytes(render, description.Width, description.Height, format);
            var allocation = DirectXResourceMemory.Reserve(DirectXResourceMemory.For(render), bytes, 0, "public-color-surface");
            ID2D1Bitmap1? bitmap = null;
            try
            {
                // D2D ビットマップはストレート画素の搬送に使う。論理アルファは面の情報で区別する。
                var size = new SizeI(description.Width, description.Height);
                bitmap = data == 0 ? render.CreateBitmap(size, properties) : render.CreateBitmap(size, data, stride, properties);
                allocation?.Commit();
                var result = new FrameImageHold(bitmap, [], allocation);
                bitmap = null;
                allocation = null;
                return result;
            }
            finally
            {
                try { bitmap?.Dispose(); }
                finally { allocation?.Dispose(); }
            }
        }
    }
}
