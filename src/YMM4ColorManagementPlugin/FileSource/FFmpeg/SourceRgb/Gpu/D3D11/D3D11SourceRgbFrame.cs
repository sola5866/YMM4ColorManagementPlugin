// GPUで変換したCanonicalフレームとそのテクスチャーの寿命を管理する。
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11
{
    internal sealed class D3D11SourceRgbFrame : IDisposable
    {
        private ID3D11Texture2D? texture;
        private Action? release;
        private InputMemoryShare? memory;

        internal D3D11SourceRgbFrame(
            ID3D11Texture2D texture,
            int width,
            int height,
            DecodedFrameTiming timing, Action? release = null, InputMemoryShare? memory = null)
        {
            this.release = release;
            this.memory = memory;
            this.texture = texture ?? throw new ArgumentNullException(nameof(texture));
            Width = width;
            Height = height;
            Timing = timing;
        }

        internal ID3D11Texture2D Texture => texture
            ?? throw new ObjectDisposedException(nameof(D3D11SourceRgbFrame));
        internal int Width
        {
            get;
        }
        internal int Height
        {
            get;
        }
        internal DecodedFrameTiming Timing
        {
            get;
        }
        internal InputMemoryShare? PhysicalMemory => memory;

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
            catch { memory?.Isolate(); throw; }
            finally { try { Interlocked.Exchange(ref release, null)?.Invoke(); } finally { Interlocked.Exchange(ref memory, null)?.Dispose(); } }
        }
    }
}
