using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // 一つのデバイス世代に属するコピー先と入力ビュー。変換の借用が返った後だけ再使用する。
    internal sealed class FfmpegD3D11CopySurfacePool(ID3D11Device device, InputGpuMemoryBudget? capacity) : IDisposable
    {
        private readonly record struct SurfaceKey(Format Format, int Width, int Height);

        private const int IdleLimit = 2;
        private readonly object gate = new();
        private readonly List<Surface> idle = new(IdleLimit);
        private bool closed;
        private SurfaceKey currentKey;

        internal (ID3D11Texture2D Texture, InputMemoryShare Memory, DecodedGpuSurfaceViews Views) Acquire(
            Format format, int width, int height)
        {
            var key = new SurfaceKey(format, width, height);
            Surface? match = null;
            Surface[] retired = [];
            lock (gate)
            {
                if (currentKey != key)
                {
                    currentKey = key;
                    retired = [.. idle];
                    idle.Clear();
                }

                if (idle.Count != 0)
                {
                    match = idle[^1];
                    idle.RemoveAt(idle.Count - 1);
                }
            }

            ReleaseSurfaces(retired);
            var surface = match ?? new Surface(device, capacity, key);
            // GPU に提出する変換も同じ借用を保持する。コピー側と変換側の最後の返却で枠を返す。
            var claim = new InputMemoryAllocation((static () => { }, surface.Isolate, () => Return(surface), null));
            var memory = InputMemoryShare.Own(claim)!;
            try { return (surface.Texture.QueryInterface<ID3D11Texture2D>(), memory, surface.Views); }
            catch { memory.Dispose(); throw; }
        }

        private void Return(Surface surface)
        {
            lock (gate)
            {
                if (!closed && !surface.Isolated && surface.Key == currentKey && idle.Count < IdleLimit)
                {
                    idle.Add(surface);
                    return;
                }
            }
            surface.Dispose();
        }

        public void Dispose()
        {
            Surface[] returned;
            lock (gate)
            {
                closed = true;
                returned = [.. idle];
                idle.Clear();
            }

            ReleaseSurfaces(returned);
        }

        private static void ReleaseSurfaces(Surface[] returned)
        {
            List<Exception>? failures = null;
            foreach (var surface in returned)
            {
                try { surface.Dispose(); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            if (failures is not null)
            {
                throw new AggregateException("Decoder copy surface pool cleanup failed.", failures);
            }
        }

        private sealed class Surface : IDisposable
        {
            private readonly InputMemoryAllocation? memory;
            internal bool Isolated { get; private set; }
            internal SurfaceKey Key { get; }
            internal ID3D11Texture2D Texture { get; }
            internal DecodedGpuSurfaceViews Views { get; }

            internal Surface(ID3D11Device device, InputGpuMemoryBudget? capacity, SurfaceKey key)
            {
                Key = key;
                var (format, width, height) = key;
                var (lumaFormat, chromaFormat) = DecodedGpuSurfaceViews.GetFormats(format);
                var bytes = FfmpegD3D11VaPendingCopy.CopyByteCount(format, width, height);
                memory = InputResourceMemory.Reserve(capacity, bytes, 0, "decoder-mandatory-copy");
                ID3D11Texture2D? texture = null;
                ID3D11ShaderResourceView? luma = null, chroma = null;
                try
                {
                    const FormatSupport viewSupport = FormatSupport.Texture2D | FormatSupport.ShaderLoad;
                    RequireFormat(format, FormatSupport.Texture2D);
                    RequireFormat(lumaFormat, viewSupport);
                    if (chromaFormat != Format.Unknown)
                    {
                        RequireFormat(chromaFormat, viewSupport);
                    }

                    FfmpegD3D11VaPendingCopy.BeforeDestinationAllocationForTests?.Invoke();
                    texture = device.CreateTexture2D(new Texture2DDescription(format, width, height, mipLevels: 1,
                        bindFlags: BindFlags.ShaderResource));
                    luma = CreateView(lumaFormat);
                    chroma = chromaFormat == Format.Unknown ? null : CreateView(chromaFormat);
                    Views = DecodedGpuSurfaceViews.Create(device, texture, format, width, height, luma, chroma);
                    memory?.Commit();
                    Texture = texture;
                }
                catch
                {
                    try { Release(texture, luma, chroma); }
                    finally { memory?.Dispose(); }
                    throw;
                }

                ID3D11ShaderResourceView CreateView(Format format) => device.CreateShaderResourceView(texture!,
                    new ShaderResourceViewDescription(texture!, ShaderResourceViewDimension.Texture2D, format, mipLevels: 1));

                void RequireFormat(Format format, FormatSupport required)
                {
                    if ((device.CheckFormatSupport(format) & required) != required)
                    {
                        throw new NotSupportedException($"The decoder copy pool cannot use {format} as {required}.");
                    }
                }
            }

            internal void Isolate()
            {
                Isolated = true;
                memory?.Isolate();
            }

            private void Release(ID3D11Texture2D? texture, ID3D11ShaderResourceView? luma, ID3D11ShaderResourceView? chroma)
            {
                try
                {
                    try { chroma?.Dispose(); }
                    finally { try { luma?.Dispose(); } finally { texture?.Dispose(); } }
                }
                catch
                {
                    Isolate();
                    NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { texture, luma, chroma }
                        .OfType<SharpGen.Runtime.ComObject>().Where(static resource => resource.NativePointer != 0));
                    throw;
                }
            }

            public void Dispose()
            {
                if (Isolated)
                {
                    NativeResourceIsolation.Retain(Views.Chroma is { } chroma
                        ? [Texture, Views.Luma, chroma] : [Texture, Views.Luma]);
                    return;
                }

                try { Release(Texture, Views.Luma, Views.Chroma); }
                finally { memory?.Dispose(); }
            }
        }
    }
}
