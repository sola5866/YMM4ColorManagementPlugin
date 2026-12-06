using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct2D1;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    // YMM4 の標準コールバックから受け取った CPU 読み取り可能な BGRA を、応答を返す前にコピーする。色変換は後段が担当する。
    internal sealed class StandardFrameUpload : IDisposable
    {
        private readonly ID3D11Device device = null!;
        private readonly ID3D11DeviceContext immediate = null!;
        private readonly ID2D1Device d2d = null!;
        private readonly ID2D1DeviceContext context = null!;
        private readonly ID2D1Bitmap1 bitmap = null!;
        private readonly float[] pixels;
        private readonly int width, height;
        private IResourceMemoryAllocation? memory;
        private bool isolated;
        internal unsafe StandardFrameUpload(int width, int height)
        {
            this.width = width;
            this.height = height;
            pixels = [];
            try
            {
                Vortice.Direct3D11.D3D11.D3D11CreateDevice(0, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [Vortice.Direct3D.FeatureLevel.Level_11_0], out device, out immediate).CheckError();
                var services = WriterMemoryServices.Standalone(device);
                memory = services.Reserve(checked((long)width * height * 16), checked((long)width * height * 16), "writer-standard-upload");
                pixels = new float[checked(width * height * 4)];
                using var dxgi = device.QueryInterface<IDXGIDevice>();
                d2d = D2D1.D2D1CreateDevice(dxgi);
                context = d2d.CreateDeviceContext();
                fixed (float* data = pixels)
                {
                    bitmap = context.CreateBitmap(new(width, height), (nint)data, width * 16, new BitmapProperties1(new(Format.R32G32B32A32_Float, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96));
                }

                memory.Commit();
            }
            catch { Dispose(); throw; }
        }
        internal unsafe ID2D1Bitmap1 Upload(byte[] bytes)
        {
            if (isolated)
            {
                throw new InvalidOperationException("Standard upload is isolated.");
            }

            if (bytes.Length != checked(width * height * 4))
            {
                throw new InvalidDataException("Standard frame dimensions differ.");
            }

            for (int i = 0; i < bytes.Length; i += 4)
            {
                pixels[i] = bytes[i + 2] / 255f;
                pixels[i + 1] = bytes[i + 1] / 255f;
                pixels[i + 2] = bytes[i] / 255f;
                pixels[i + 3] = bytes[i + 3] / 255f;
            }
            fixed (float* data = pixels)
            {
                bitmap.CopyFromMemory((nint)data, width * 16).CheckError();
            }

            return bitmap;
        }
        internal void Isolate()
        {
            if (isolated)
            {
                return;
            }

            isolated = true;
            memory?.Isolate();
            NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { bitmap, context, d2d, immediate, device }.OfType<SharpGen.Runtime.ComObject>().Where(x => x.NativePointer != 0));
        }
        public void Dispose()
        {
            if (isolated)
            {
                return;
            }

            var errors = new List<Exception>();
            foreach (var resource in new IDisposable?[] { bitmap, context, d2d, immediate, device })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception e) { errors.Add(e); }
            }

            if (errors.Count != 0)
            {
                Isolate();
                throw new AggregateException(errors);
            }
            memory?.Dispose();
            memory = null;
        }
    }
}
