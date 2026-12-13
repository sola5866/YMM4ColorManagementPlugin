using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal sealed partial class D3D11CrossDeviceCanonicalBridge
    {
        /// <summary>生成側と描画側のテクスチャー参照を所有する共有公開面。</summary>
        internal sealed class SharedPublicationSurface(nint producerDevice, nint consumerDevice, long drawDeviceGeneration,
            int width, int height, Format format,
            ID3D11Texture2D producerTexture, ID3D11Texture2D consumerTexture, ID3D11UnorderedAccessView? view,
            InputMemoryShare? memory, D3D11PublicationSurfaceBudget.Surface physicalSurface) : IDisposable
        {
            private bool closed;
            internal nint ProducerDevice => producerDevice;
            internal nint ConsumerDevice => consumerDevice;
            internal long DrawDeviceGeneration => drawDeviceGeneration;
            internal int Width => width;
            internal int Height => height;
            internal Format Format => format;
            internal ID3D11Texture2D ProducerTexture => producerTexture;
            internal ID3D11Texture2D ConsumerTexture => consumerTexture;
            internal D3D11ColorEncodingDispatch.ValidatedOutput ShaderOutput
                => WritableOutput ?? throw new InvalidOperationException("The shared surface has no shader output view.");
            internal D3D11ColorEncodingDispatch.ValidatedOutput? WritableOutput
            {
                get;
            }
                = view is null ? null : new(producerTexture, view, memory, producerDevice, width, height, format);

            internal void Isolate()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                memory?.Isolate();
                NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { view, consumerTexture, producerTexture }
                    .OfType<SharpGen.Runtime.ComObject>().Where(value => value.NativePointer != 0));
                memory?.Dispose();
            }

            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                try
                {
                    view?.Dispose();
                    consumerTexture.Dispose();
                    producerTexture.Dispose();
                }
                catch
                {
                    Isolate();
                    throw;
                }

                closed = true;
                memory?.Dispose();
                physicalSurface.Dispose();
            }
        }
    }
}
