// コピー済みGPU入力とその解放責任を保持する。
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    internal sealed class FfmpegOwnedGpuInput : IDecodedGpuInput
    {
        private ID3D11Texture2D? texture;
        private InputMemoryShare? memory;

        internal FfmpegOwnedGpuInput(ID3D11Texture2D texture, int width, int height, InputMemoryShare? memory = null,
            DecodedGpuSurfaceViews? surfaceViews = null)
        {
            this.texture = texture;
            this.memory = memory;
            Width = width;
            Height = height;
            SurfaceViews = surfaceViews;
        }

        public ID3D11Texture2D Texture => texture
            ?? throw new ObjectDisposedException(nameof(FfmpegOwnedGpuInput));
        public int Width
        {
            get;
        }
        public int Height
        {
            get;
        }
        public int Subresource => 0;
        public InputMemoryShare? PhysicalMemory => memory;
        public DecodedGpuSurfaceViews? SurfaceViews { get; }
        internal FfmpegOwnedGpuInput Borrow()
        {
            var alias = Texture.QueryInterface<ID3D11Texture2D>();
            try
            {
                return new(alias, Width, Height, memory?.Share(), SurfaceViews);
            }
            catch { alias.Dispose(); throw; }
        }

        public void Dispose()
        {
            var owned = Interlocked.Exchange(ref texture, null);
            if (owned is null)
            {
                return;
            }

            try
            {
                owned.Dispose();
            }
            catch { memory?.Isolate(); if (owned.NativePointer != 0) { NativeResourceIsolation.Retain([owned]); } throw; }
            finally { Interlocked.Exchange(ref memory, null)?.Dispose(); }
        }
    }
}
