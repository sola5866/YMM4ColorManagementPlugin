using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
{
    // 入力は BT.709 原色・ガンマ 2.4 で符号化された乗算済みアルファ付き RGB。マッピング係数と出力範囲を制限する GPU 処理本体はカラーマネジメント経路と共有する。
    internal sealed class StandardSdrColorBackend : IColorTextureTransform
    {
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Constants(uint Width, uint Height, uint ToneMode, uint GamutMode, float White, float Peak, float HlgGamma, float GamutStart,
            float TonePeak, float ToneOutput, float ToneKnee, float ToneScale, float ToneCoefficient, float ChannelMix, float Wide, float Encoding, System.Numerics.Vector4 GamutLuma);
        private static readonly Lazy<byte[]> Bytecode = new(() => ShaderBytecodeResource.Read(
            typeof(StandardSdrColorBackend).Assembly, "YMM4ColorManagementPlugin.FileWriter.FFmpeg.Shaders.StandardSdr.cso"));
        private readonly ID3D11ComputeShader shader = null!;
        private readonly ID3D11Buffer constants = null!;
        private readonly ID3D11Texture2D encoded = null!;
        private readonly ID3D11ShaderResourceView view = null!;
        private readonly ID3D11UnorderedAccessView encodedUav = null!;
        private readonly Constants values;
        private readonly int width, height;
        private IResourceMemoryAllocation? memory;
        private int disposed;
        private bool isolated;

        internal StandardSdrColorBackend(ID3D11Device device, int width, int height, WriterColorTransformPlan transform, WriterMemoryServices services)
        {
            this.width = width;
            this.height = height;
            var m = transform.Mapping.Tone;
            var tone = m.Kind == ToneMappingKind.RgbClip ? MobiusToneMappingPlan.CreateRgbClip(m.OutputPeakNits!.Value)
                : MobiusToneMappingPlan.Create(m.InputPeakNits!.Value, m.OutputPeakNits!.Value, m.KneeNits!.Value,
                    Math.Pow(2, m.ExposureEv!.Value), 1 - m.HighlightSaturationPercent!.Value / 100);
            var compression = transform.Mapping.Gamut.StartPercent;
            bool wide = transform.Profile is not ("sdr-bt709" or "srgb");
            float[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];
            float[] to2020 = [.6274039f, .32928304f, .043313067f, .06909729f, .9195404f, .011362316f, .01639144f, .08801331f, .89559525f];
            var gamut = GamutMappingPlan.Create(compression is null ? 1 : 2, compression ?? 80, (float)(transform.Peak / 100), identity, wide ? identity : to2020);
            float encoding = transform.Profile switch
            {
                "hdr-bt2100-pq" => 1,
                "hdr-bt2100-hlg" => 2,
                "srgb" => 3,
                _ => 0,
            };
            values = new((uint)width, (uint)height, (uint)tone.Mode, (uint)gamut.Mode, (float)transform.White, (float)transform.Peak, (float)(transform.Space.Transfer.SystemGamma ?? 1), gamut.Start,
                tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, wide ? 1 : 0, encoding, new(gamut.Weights, 0));
            try
            {
                memory = services.Reserve(checked((long)width * height * 16 + Marshal.SizeOf<Constants>()), 0, "writer-standard-color");
                shader = device.CreateComputeShader(Bytecode.Value);
                constants = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer));
                encoded = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float, width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess));
                view = device.CreateShaderResourceView(encoded);
                encodedUav = device.CreateUnorderedAccessView(encoded);
                memory.Commit();
            }
            catch (Exception error) { try { Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
        }

        public ID3D11Texture2D EncodedTexture => encoded;
        public ID3D11ShaderResourceView EncodedView => view;

        public void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, ref bool submitted)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            submitted = true;
            context.UpdateSubresource(values, constants);
            context.CSSetShader(shader);
            context.CSSetConstantBuffer(0, constants);
            context.CSSetShaderResource(0, source);
            context.CSSetUnorderedAccessView(0, encodedUav);
            context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            context.CSSetShaderResource(0, null);
            context.CSSetUnorderedAccessView(0, null);
            context.CSSetConstantBuffer(0, null);
            context.CSSetShader(null);
        }

        public void IsolateMemory()
        {
            if (isolated)
            {
                return;
            }

            isolated = true;
            memory?.Isolate();
            var resources = new SharpGen.Runtime.ComObject?[] { shader, constants, encoded, view, encodedUav }
                .OfType<SharpGen.Runtime.ComObject>().Where(x => x.NativePointer != 0).ToArray();
            if (resources.Length != 0)
            {
                NativeResourceIsolation.Retain(resources);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0 || isolated)
            {
                return;
            }

            var errors = new List<Exception>();
            foreach (var resource in new IDisposable?[] { encodedUav, view, encoded, constants, shader })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                IsolateMemory();
                throw new AggregateException(errors);
            }
            memory?.Dispose();
            memory = null;
        }
    }
}
