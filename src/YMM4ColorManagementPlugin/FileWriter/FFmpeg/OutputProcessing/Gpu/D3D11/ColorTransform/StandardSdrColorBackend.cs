using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
{
    // 入力は BT.709 原色・ガンマ 2.4 で符号化された乗算済みアルファ付き RGB。マッピング係数と出力範囲を制限する GPU 処理本体はカラーマネジメント経路と共有する。
    internal sealed class StandardSdrColorBackend : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct Constants(uint Width, uint Height, uint ToneMode, uint GamutMode, float White, float Peak, float HlgGamma, float GamutStart,
            float TonePeak, float ToneOutput, float ToneKnee, float ToneScale, float ToneCoefficient, float ChannelMix, float Pad0, float Pad1, System.Numerics.Vector4 GamutLuma);
        private readonly ID3D11ComputeShader shader = null!;
        private readonly ID3D11Buffer constants = null!;
        private readonly ID3D11Texture2D encoded = null!, validation = null!;
        private readonly ID3D11ShaderResourceView view = null!;
        private readonly ID3D11UnorderedAccessView encodedUav = null!, validationUav = null!;
        private readonly Constants values;
        private readonly int width, height;
        private IResourceMemoryAllocation? memory;
        private int disposed; private bool isolated;
        internal StandardSdrColorBackend(ID3D11Device device, int width, int height, WriterColorTransformPlan transform, WriterMemoryServices services)
        {
            this.width = width;
            this.height = height;
            var m = transform.Description.Mapping;
            var tone = m.Tone == "clip" ? MobiusToneMappingPlan.CreateRgbClip(m.Automatic ? transform.Peak : m.ClippingNits) :
                MobiusToneMappingPlan.Create(m.InputPeakNits, m.Automatic ? transform.Peak : m.OutputPeakNits, m.Automatic ? transform.Peak * .5 : m.KneeNits, m.Automatic ? 1 : Math.Pow(2, m.ExposureEv), m.Automatic ? 0 : 1 - m.HighlightSaturationPercent / 100);
            bool wide = transform.Profile is not ("sdr-bt709" or "srgb");
            float[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];
            float[] to2020 = [.6274039f, .32928304f, .043313067f, .06909729f, .9195404f, .011362316f, .01639144f, .08801331f, .89559525f];
            var gamut = GamutMappingPlan.Create(m.Gamut == "clip" ? 1 : 2, m.CompressionStartPercent, (float)(transform.Peak / 100), identity, wide ? identity : to2020);
            values = new((uint)width, (uint)height, (uint)tone.Mode, (uint)gamut.Mode, (float)transform.White, (float)transform.Peak, (float)transform.HlgGamma, gamut.Start,
                tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, 0, 0, new(gamut.Weights, 0));
            try
            {
                memory = services.Reserve(checked((long)width * height * 16 + Marshal.SizeOf<Constants>() + 4), 0, "writer-standard-color");
                using var code = Compiler.Compile(BuildSource(transform.Profile), "Transform", "Writer.StandardSdr.hlsl", "cs_5_0");
                shader = device.CreateComputeShader(code.AsBytes());
                constants = device.CreateBuffer(new BufferDescription(Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer));
                encoded = device.CreateTexture2D(new Texture2DDescription(Format.R32G32B32A32_Float, width, height, mipLevels: 1, bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess));
                view = device.CreateShaderResourceView(encoded);
                encodedUav = device.CreateUnorderedAccessView(encoded);
                validation = device.CreateTexture2D(new Texture2DDescription(Format.R32_UInt, 1, 1, mipLevels: 1, bindFlags: BindFlags.UnorderedAccess));
                validationUav = device.CreateUnorderedAccessView(validation);
                memory.Commit();
            }
            catch (Exception error) { try { Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
        }
        internal object[] Export() => [(Action<ID3D11DeviceContext,ID3D11ShaderResourceView,Action>)Dispatch,
            (Func<ID3D11Texture2D>)(()=>encoded),(Func<ID3D11ShaderResourceView>)(()=>view),
            (Func<ID3D11Texture2D>)(()=>validation),(Action)Isolate,this];
        private void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView source, Action submitted)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            submitted();
            context.UpdateSubresource(values, constants);
            context.ClearUnorderedAccessView(validationUav, new Int4());
            context.CSSetShader(shader);
            context.CSSetConstantBuffer(0, constants);
            context.CSSetShaderResource(0, source);
            context.CSSetUnorderedAccessView(0, encodedUav);
            context.CSSetUnorderedAccessView(1, validationUav);
            context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            context.CSSetShaderResource(0, null);
            context.CSSetUnorderedAccessView(0, null);
            context.CSSetUnorderedAccessView(1, null);
            context.CSSetConstantBuffer(0, null);
            context.CSSetShader(null);
        }
        private void Isolate()
        {
            if (isolated)
            {
                return;
            }

            isolated = true;
            memory?.Isolate();
            var resources = new SharpGen.Runtime.ComObject?[] { shader, constants, encoded, view, encodedUav, validation, validationUav }.OfType<SharpGen.Runtime.ComObject>().Where(x => x.NativePointer != 0).ToArray();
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
            foreach (var resource in new IDisposable?[] { validationUav, validation, encodedUav, view, encoded, constants, shader })
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                Isolate();
                throw new AggregateException(errors);
            }
            memory?.Dispose();
            memory = null;
        }
        internal static string BuildSource(string profile)
        {
            bool wide = profile is not ("sdr-bt709" or "srgb");
            var matrix = wide ? "float3x3(0.627403895934699,0.329283038377883,0.043313065687418,0.069097289358232,0.919540395075459,0.011362315566309,0.016391438875150,0.088013307877226,0.895595253247624)" : "float3x3(1,0,0,0,1,0,0,0,1)";
            var source = """
float EncodeGamma(float x){return sign(x)*pow(abs(x),1.0/2.4);}
float EncodeSrgb(float x){return x<=0.0031308?12.92*x:1.055*pow(x,1.0/2.4)-0.055;}
float EncodePq(float x){float p=pow(max(x,0),2610.0/16384.0);return pow((3424.0/4096.0+(2413.0/128.0)*p)/(1+(2392.0/128.0)*p),2523.0/32.0);}
float EncodeHlg(float x){return x<=1.0/12.0?sqrt(max(0,3*x)):0.17883277*log(12*x-0.28466892)+0.55991073;}
""";
            var decode = "if(any(p!=0)){float3 v=p.rgb/p.a;p.rgb=sign(v)*pow(abs(v),2.4)*p.a*(White/100.0);}";
            string encode = profile switch
            {
                "hdr-bt2100-pq" => "float3 scene=n/100.0;float3 encoded=float3(EncodePq(scene.r),EncodePq(scene.g),EncodePq(scene.b));",
                "hdr-bt2100-hlg" => "float3 q=n/10.0;float y=dot(float3(0.2627002120112671,0.6779980715188708,0.0593017164698620),abs(q));float3 scene=y==0?0:q*pow(y,1.0/1.2-1.0);float3 encoded=float3(EncodeHlg(scene.r),EncodeHlg(scene.g),EncodeHlg(scene.b));",
                "srgb" => "float3 scene=n/(White/100.0);float3 encoded=float3(EncodeSrgb(scene.r),EncodeSrgb(scene.g),EncodeSrgb(scene.b));",
                _ => "float3 scene=n/(White/100.0);float3 encoded=float3(EncodeGamma(scene.r),EncodeGamma(scene.g),EncodeGamma(scene.b));",
            };
            return BoundedOutputShaderBody.Build(source, matrix, encode, decode, "encoded");
        }
    }
}
