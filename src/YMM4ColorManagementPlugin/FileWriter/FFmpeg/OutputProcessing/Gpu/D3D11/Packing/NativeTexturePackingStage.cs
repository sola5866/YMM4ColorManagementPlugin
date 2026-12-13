using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Packing
{
    /// <summary>色変換済みの RGB を、エンコーダーから借りた P010 テクスチャの各面へ直接書き込みます。</summary>
    internal sealed class NativeTexturePackingStage : IDisposable
    {
        private readonly int width, height;
        private readonly ID3D11ComputeShader luma, chroma;
        private readonly ID3D11Buffer constants;
        private int disposed;

        internal NativeTexturePackingStage(ID3D11Device device, ResolvedOutputLayout layout)
        {
            width = layout.Width;
            height = layout.Height;
            if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0 ||
                layout.Storage.PixelFormat != "p010le" || layout.SignalBitDepth != 10 ||
                layout.Range != "limited" || layout.ChromaLocation != "left")
            {
                throw new FormatException("Native packing requires even P010 dimensions, limited range and left chroma.");
            }

            try
            {
                luma = CreateShader(device, "PackNativeY");
                chroma = CreateShader(device, "PackNativeUv");
                constants = GpuPackingStage.CreateConstants(device, layout);
            }
            catch (Exception primary)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new GpuOutputResourceCleanupException("Native packing construction and rollback failed.", primary, cleanup); }
                throw;
            }
        }

        private static ID3D11ComputeShader CreateShader(ID3D11Device device, string name) =>
            device.CreateComputeShader(ShaderBytecodeResource.Read(typeof(NativeTexturePackingStage).Assembly,
                $"YMM4ColorManagementPlugin.FileWriter.FFmpeg.Shaders.{name}.cso"));

        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView encoded,
            ID3D11UnorderedAccessView y, ID3D11UnorderedAccessView uv)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            try
            {
                context.CSSetConstantBuffer(0, constants);
                context.CSSetShaderResource(0, encoded);
                context.CSSetShader(luma);
                context.CSSetUnorderedAccessView(0, y);
                context.Dispatch(Groups(width), Groups(height), 1);

                // 同一リソースの別プレーンに切り替える前に Y 面のバインドを解く。
                context.CSSetUnorderedAccessView(0, null!);
                context.CSSetShader(chroma);
                context.CSSetUnorderedAccessView(0, uv);
                context.Dispatch(Groups(width / 2), Groups(height / 2), 1);
            }
            finally
            {
                GpuPackingStage.ClearComputeBindings(context);
            }
        }

        // StorePlane の numthreads(16,16,1) と対応する。端数のスレッドは各面の寸法で除外する。
        private static int Groups(int extent) => (extent - 1) / 16 + 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                GpuPackingStage.DisposeAll(constants, chroma, luma);
            }
            catch
            {
                NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { constants, chroma, luma }
                    .OfType<SharpGen.Runtime.ComObject>().Where(resource => resource.NativePointer != 0));
                throw;
            }
        }
    }
}
