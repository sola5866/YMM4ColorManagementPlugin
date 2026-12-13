using YMM4ColorManagementPlugin.Rendering.DirectX;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
{
    // 呼び出し元が完了を確認するか、完了不明のバックエンドを隔離するまで、ビューを借用する。
    internal sealed class GpuColorTransformStage : IDisposable
    {
        private readonly IColorTextureTransform backend;
        private int disposed;

        internal GpuColorTransformStage(ID3D11Device device, int width, int height, Func<ID3D11Device, int, int, IColorTextureTransform> factory)
            => backend = factory(device, width, height);

        internal ID3D11Texture2D EncodedTexture => backend.EncodedTexture;
        internal ID3D11ShaderResourceView EncodedView => backend.EncodedView;

        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, ref bool submitted)
            => backend.Dispatch(context, source, ref submitted);

        internal void IsolateMemory() => backend.IsolateMemory();

        internal unsafe void LoadEncodedForTests(ID3D11Device device, ID3D11DeviceContext context, Half[] values)
        {
            var target = EncodedTexture;
            var d = target.Description;
            if (values.Length != checked(d.Width * d.Height * 4))
            {
                throw new ArgumentException("Encoded test extent differs.");
            }

            fixed (float* data = Array.ConvertAll(values, x => (float)x))
            {
                using var input = device.CreateTexture2D(new Texture2DDescription(Vortice.DXGI.Format.R32G32B32A32_Float,
                    d.Width, d.Height, mipLevels: 1, bindFlags: BindFlags.None), [new SubresourceData(data, d.Width * 16)]);
                context.CopyResource(target, input);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                try
                {
                    backend.Dispose();
                }
                finally
                {
                    GpuOutputConstructionTestHooks.ObserveDisposed("color-transform");
                }
            }
        }
    }
}
