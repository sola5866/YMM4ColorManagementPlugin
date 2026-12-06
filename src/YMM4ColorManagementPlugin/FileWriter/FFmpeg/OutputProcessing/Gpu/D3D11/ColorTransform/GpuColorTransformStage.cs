using Vortice.Direct3D11;
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
{
    // 呼び出し元が完了を確認するか、完了不明のバックエンドを隔離するまで、ビューを借用する。
    internal sealed class GpuColorTransformStage : IDisposable
    {
        private readonly Action<ID3D11DeviceContext, ID3D11ShaderResourceView, Action> dispatch;
        private readonly Func<ID3D11Texture2D> texture, validation;
        private readonly Func<ID3D11ShaderResourceView> view;
        private readonly Action isolate;
        private readonly IDisposable lifetime;
        private int disposed;
        internal GpuColorTransformStage(ID3D11Device device, int width, int height, GpuOutputProfile profile, WriterColorTransformPlan transform, Func<ID3D11Device, int, int, object[]> factory)
        {
            var values = factory(device, width, height);
            if (values.Length != 6)
            {
                throw new InvalidDataException("Writer color backend contract differs.");
            }

            lifetime = (IDisposable)values[5];
            try
            {
                dispatch = (Action<ID3D11DeviceContext, ID3D11ShaderResourceView, Action>)values[0];
                texture = (Func<ID3D11Texture2D>)values[1];
                view = (Func<ID3D11ShaderResourceView>)values[2];
                validation = (Func<ID3D11Texture2D>)values[3];
                isolate = (Action)values[4];
            }
            catch (Exception original) { try { lifetime.Dispose(); } catch (Exception cleanup) { throw new AggregateException(original, cleanup); } throw; }
        }
        internal ID3D11Texture2D EncodedTexture => texture();
        internal ID3D11ShaderResourceView EncodedView => view();
        internal ID3D11Texture2D ValidationTexture => validation();
        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, ID3D11Buffer constants, ref bool submitted)
        {
            bool observed = false;
            try
            {
                dispatch(context, source, () => observed = true);
            }
            // 例外フィルターは最初の走査で finally より先に評価される。ここで例外を捕捉し、
            // バックエンドの finally の通知を済ませてから、呼び出し元が送信状態を評価できるようにする。
            catch { submitted |= observed; throw; }
            submitted |= observed;
        }
        internal void IsolateMemory() => isolate();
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
                using (var input = device.CreateTexture2D(new Texture2DDescription(Vortice.DXGI.Format.R32G32B32A32_Float, d.Width, d.Height, mipLevels: 1, bindFlags: BindFlags.None), [new SubresourceData(data, d.Width * 16)]))
                {
                    context.CopyResource(target, input);
                    using var check = device.CreateUnorderedAccessView(ValidationTexture);
                    context.ClearUnorderedAccessView(check, new Vortice.Mathematics.Int4());
                }
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                try
                {
                    lifetime.Dispose();
                }
                finally { GpuOutputConstructionTestHooks.ObserveDisposed("color-transform"); }
            }
        }
    }
}
