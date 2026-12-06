using Vortice.D3DCompiler;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Resize
{
    /// <summary>ジョブごとに符号化済み RGB をリサイズします。CPU で座標を求め、GPU の結果を指定された FP16 または FP32 に格納します。</summary>
    internal sealed class GpuEncodedRgbResizeStage : IDisposable
    {
        private readonly int width, height;
        private readonly ID3D11ComputeShader shader;
        private readonly ID3D11Buffer coordinates;
        private readonly ID3D11ShaderResourceView coordinatesSrv, outputSrv;
        private readonly ID3D11Texture2D output;
        private readonly ID3D11UnorderedAccessView outputUav;
        private int disposed;
        private static readonly Lazy<byte[]> Bytecode = new(() =>
        {
            using var blob = Compiler.Compile(Source, "Resize", "YMM4Hdr.FfmpegWriterResize.hlsl", "cs_5_0");
            return blob.AsBytes();
        });
        private static readonly Lazy<byte[]> FloatBytecode = new(() =>
        {
            using var blob = Compiler.Compile(Source.Replace("float4(RoundHalfEven(rgb.r),RoundHalfEven(rgb.g),RoundHalfEven(rgb.b),1.0)", "float4(rgb,1.0)", StringComparison.Ordinal), "Resize", "YMM4Rgb.FfmpegWriterResize.hlsl", "cs_5_0");
            return blob.AsBytes();
        });

        internal unsafe GpuEncodedRgbResizeStage(ID3D11Device device, int sourceWidth, int sourceHeight, int width, int height, bool float32 = false, WriterMemoryServices? memoryServices = null)
        {
            this.width = width;
            this.height = height;
            try
            {
                shader = device.CreateComputeShader(float32 ? FloatBytecode.Value : Bytecode.Value);
                using var workspace = memoryServices?.Cpu.Reserve(checked(16L * (width + height)), "writer-resize-coordinates");
                var axes = new System.Numerics.Vector4[checked(width + height)];
                workspace?.Commit();
                FillAxis(axes.AsSpan(0, width), sourceWidth);
                FillAxis(axes.AsSpan(width, height), sourceHeight);
                fixed (System.Numerics.Vector4* data = axes)
                {
                    coordinates = device.CreateBuffer(new BufferDescription(checked(axes.Length * 16), BindFlags.ShaderResource,
                        usage: ResourceUsage.Immutable, miscFlags: ResourceOptionFlags.BufferStructured, structureByteStride: 16), new SubresourceData(data));
                }

                coordinatesSrv = device.CreateShaderResourceView(coordinates);
                output = device.CreateTexture2D(new Texture2DDescription(float32 ? Format.R32G32B32A32_Float : Format.R16G16B16A16_Float, width, height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.UnorderedAccess));
                outputSrv = device.CreateShaderResourceView(output);
                outputUav = device.CreateUnorderedAccessView(output);
            }
            catch (Exception error)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new GpuOutputResourceCleanupException("Resize construction and rollback failed.", error, cleanup); }
                throw;
            }
        }

        private static void FillAxis(Span<System.Numerics.Vector4> axis, int sourceLength)
        {
            for (int i = 0; i < axis.Length; i++)
            {
                double position = Math.Clamp((i + .5) * sourceLength / axis.Length - .5, 0, sourceLength - 1);
                int first = (int)position;
                axis[i] = new(first, Math.Min(first + 1, sourceLength - 1), (float)(position - first), 0);
            }
        }

        internal ID3D11ShaderResourceView EncodedView => outputSrv;
        internal ID3D11Texture2D EncodedTexture => output;
        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView input)
        {
            context.CSSetShader(shader);
            context.CSSetShaderResource(0, input);
            context.CSSetShaderResource(1, coordinatesSrv);
            context.CSSetUnorderedAccessView(0, outputUav);
            context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            context.CSSetUnorderedAccessView(0, null!);
            context.CSSetShaderResource(1, null!);
            context.CSSetShaderResource(0, null!);
            context.CSSetShader(null!);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            Exception? failure = null;
            foreach (var resource in new IDisposable?[] { outputUav, outputSrv, output, coordinatesSrv, coordinates, shader })
            {
                try
                {
                    GpuOutputConstructionTestHooks.DisposeNative(resource, "resize");
                }
                catch (Exception error) { failure ??= error; }
            }

            if (failure is not null)
            {
                IsolateNative();
                throw new GpuOutputResourceCleanupException("Resize native cleanup failed.", failure);
            }
            GpuOutputConstructionTestHooks.ObserveDisposed("resize");
        }
        internal void IsolateNative() => NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { outputUav, outputSrv, output, coordinatesSrv, coordinates, shader }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0));

        internal const string Source = """
Texture2D<float4> Input : register(t0);
StructuredBuffer<float4> Coordinates : register(t1);
RWTexture2D<float4> Output : register(u0);
// D3D11 float narrowing and f32tof16 round toward zero. Match System.Half RNE.
float RoundHalfEven(float value)
{
    uint bits=asuint(value),exponent=(bits>>23)&255;
    if(bits<=0x33000000u)return 0.0; // <= half of the least subnormal; tie rounds to zero.
    uint shift=exponent<113u?126u-exponent:13u;
    uint significand=exponent<113u?(bits&0x7fffffu)|0x800000u:bits&0x7fffffu;
    uint result=significand>>shift;
    uint remainder=significand&((1u<<shift)-1u),midpoint=1u<<(shift-1u);
    if(remainder>midpoint||(remainder==midpoint&&(result&1u)!=0u))result++;
    if(exponent>=113u)result+=(exponent-112u)<<10;
    return f16tof32(result);
}
[numthreads(8,8,1)]
void Resize(uint3 id : SV_DispatchThreadID)
{
    uint width,height; Output.GetDimensions(width,height);
    if(id.x>=width||id.y>=height)return;
    float4 x=Coordinates[id.x],y=Coordinates[width+id.y];
    float3 a=Input.Load(int3((int)x.x,(int)y.x,0)).rgb;
    float3 b=Input.Load(int3((int)x.y,(int)y.x,0)).rgb;
    float3 d=Input.Load(int3((int)x.x,(int)y.y,0)).rgb;
    float3 e=Input.Load(int3((int)x.y,(int)y.y,0)).rgb;
    // Preserve the CPU operation order and the second FP16 rounding boundary.
    precise float3 rgb=(a+(b-a)*x.z)*(1-y.z)+(d+(e-d)*x.z)*y.z;
    Output[id.xy]=float4(RoundHalfEven(rgb.r),RoundHalfEven(rgb.g),RoundHalfEven(rgb.b),1.0);
}
""";
    }
}
