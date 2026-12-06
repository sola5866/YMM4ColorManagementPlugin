using System.Diagnostics;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Packing
{
    /// <summary>D3D11 で NV12 または P010 にパックするシェーダーと、パック済みプレーンの資源を所有します。</summary>
    internal sealed class GpuPackingStage : IDisposable
    {
        private static readonly Lazy<byte[]> SdrBytecode = new(() => Compile(SdrSource, "Pack"), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<byte[]> P010Bytecode = new(() => Compile(P010Source, "Pack"), LazyThreadSafetyMode.ExecutionAndPublication);
        private readonly int width, height;
        private readonly bool hdr;
        private readonly ID3D11ComputeShader shader;
        private readonly ID3D11Texture2D yPlane, uvPlane;
        private readonly ID3D11UnorderedAccessView yUav, uvUav;
        private int disposed;

        internal GpuPackingStage(ID3D11Device device, ResolvedOutputLayout layout)
        {
            width = layout.Width;
            height = layout.Height;
            hdr = layout.Storage.PixelFormat == "p010le";
            var tenBit = layout.SignalBitDepth == 10;
            var sx = layout.Storage.ChromaSubsampling == "4:4:4" ? 1 : 2;
            var sy = layout.Storage.ChromaSubsampling == "4:2:0" ? 2 : 1;
            try
            {
                var fixedSdr = layout is { SignalBitDepth: 8, PixelFormat: "yuv420", ChromaLocation: "center", Range: "limited", Matrix: "bt709", Storage.PixelFormat: "nv12" };
                var fixedP010 = layout is { SignalBitDepth: 10, PixelFormat: "yuv420", ChromaLocation: "center", Range: "limited", Matrix: "bt2020nc", Storage.PixelFormat: "p010le" };
                shader = device.CreateComputeShader(fixedSdr ? SdrBytecode.Value : fixedP010 ? P010Bytecode.Value : Compile(CreateSource(layout), "Pack"));
                var yFormat = tenBit ? Format.R16_UInt : Format.R8_UInt;
                var uvFormat = tenBit ? Format.R16G16_UInt : Format.R8G8_UInt;
                yPlane = device.CreateTexture2D(Texture(yFormat, width, height, BindFlags.UnorderedAccess));
                uvPlane = device.CreateTexture2D(Texture(uvFormat, width / sx, height / sy, BindFlags.UnorderedAccess));
                yUav = device.CreateUnorderedAccessView(yPlane);
                uvUav = device.CreateUnorderedAccessView(uvPlane);
            }
            catch (Exception primary)
            {
                try
                {
                    Dispose();
                }
                catch (Exception cleanup) { throw new GpuOutputResourceCleanupException("Packing construction and rollback failed.", primary, cleanup); }
                throw;
            }
        }

        internal ID3D11Texture2D YPlane => yPlane;
        internal ID3D11Texture2D UvPlane => uvPlane;

        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView encoded, ID3D11Buffer constants)
        {
            context.CSSetShader(shader);
            context.CSSetConstantBuffer(0, constants);
            context.CSSetShaderResource(0, encoded);
            context.CSSetUnorderedAccessView(0, yUav);
            context.CSSetUnorderedAccessView(1, uvUav);
            context.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            ClearComputeBindings(context, 2);
        }

        internal unsafe bool ValidateP010TieRoundingForTests(ID3D11Device device, ID3D11DeviceContext context)
        {
            if (!hdr)
            {
                throw new InvalidOperationException("P010 tie rounding is only available for an HDR processor.");
            }

            using var tieShader = device.CreateComputeShader(Compile(P010Source, "TieQuant"));
            using var output = device.CreateTexture2D(Texture(Format.R32G32_UInt, 2, 1, BindFlags.UnorderedAccess));
            using var uav = device.CreateUnorderedAccessView(output);
            using var staging = device.CreateTexture2D(Staging(Format.R32G32_UInt, 2, 1));
            using var query = device.CreateQuery(QueryType.Event);
            context.CSSetShader(tieShader);
            context.CSSetUnorderedAccessView(1, uav);
            context.Dispatch(1, 1, 1);
            ClearComputeBindings(context, 2);
            context.CopyResource(staging, output);
            context.End(query);
            var wait = Stopwatch.StartNew();
            while (!context.IsDataAvailable(query))
            {
                if (wait.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("P010 tie probe timed out.");
                }

                Thread.Yield();
            }
            var map = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var p = (uint*)map.DataPointer;
                return p[0] == (100u << 6) && p[1] == (102u << 6) && p[2] == (500u << 6) && p[3] == (502u << 6);
            }
            finally { context.Unmap(staging, 0); }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                DisposeAll(uvUav, yUav, uvPlane, yPlane, shader);
            }
            catch { IsolateNative(); throw; }
            GpuOutputConstructionTestHooks.ObserveDisposed("packing");
        }
        internal void IsolateNative() => NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { uvUav, yUav, uvPlane, yPlane, shader }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0));

        private static Texture2DDescription Texture(Format format, int width, int height, BindFlags bind) => new(format, width, height, mipLevels: 1, bindFlags: bind);
        private static Texture2DDescription Staging(Format format, int width, int height) => new(format, width, height, mipLevels: 1, bindFlags: BindFlags.None, usage: ResourceUsage.Staging, cpuAccessFlags: CpuAccessFlags.Read);
        private static void ClearComputeBindings(ID3D11DeviceContext context, int uavs)
        {
            for (int i = 0; i < uavs; i++)
            {
                context.CSSetUnorderedAccessView(i, null!);
            }

            context.CSSetShaderResource(0, null!);
            context.CSSetConstantBuffer(0, null!);
            context.CSSetShader(null!);
        }
        private static void DisposeAll(params IDisposable?[] resources)
        {
            Exception? failure = null;
            foreach (var resource in resources)
            {
                try
                {
                    GpuOutputConstructionTestHooks.DisposeNative(resource, "packing");
                }
                catch (Exception ex) { failure ??= ex; }
            }

            if (failure is not null)
            {
                throw new GpuOutputResourceCleanupException("packing native cleanup failed.", failure);
            }
        }
        private static byte[] Compile(string source, string entry)
        {
            using var blob = Compiler.Compile(source, entry, "YMM4Hdr.FfmpegWriterGpuOutput.hlsl", "cs_5_0");
            return blob.AsBytes();
        }

        internal static string CreateSource(ResolvedOutputLayout layout)
        {
            var scale = 1 << (layout.SignalBitDepth - 8);
            var maximum = (1 << layout.SignalBitDepth) - 1;
            var full = layout.Range == "full";
            var sx = layout.Storage.ChromaSubsampling == "4:4:4" ? 1 : 2;
            var sy = layout.Storage.ChromaSubsampling == "4:2:0" ? 2 : 1;
            var shift = layout.Storage.UnusedLowBits;
            var kr = layout.Matrix == "bt2020nc" ? "0.2627" : "0.2126";
            var kg = layout.Matrix == "bt2020nc" ? "0.6780" : "0.7152";
            var kb = layout.Matrix == "bt2020nc" ? "0.0593" : "0.0722";
            var yOffset = full ? 0 : 16 * scale;
            var cOffset = full ? 1 << (layout.SignalBitDepth - 1) : 128 * scale;
            var yScale = full ? maximum : 219 * scale;
            var cScale = full ? maximum : 224 * scale;
            var minimum = full ? 0 : 16 * scale;
            var yMaximum = full ? maximum : 235 * scale;
            var cMaximum = full ? maximum : 240 * scale;
            int sampleWidth = layout.PixelFormat == "yuv422" || layout.PixelFormat == "yuv420" && layout.ChromaLocation is "left" or "topleft" ? 1 : sx;
            int sampleHeight = layout.PixelFormat == "yuv420" && layout.ChromaLocation == "topleft" ? 1 : sy;
            var packing = layout.PixelFormat == "rgb" ?
                "YPlane[id.xy]=Q(c.g,false);UVPlane[id.xy]=uint2(Q(c.b,false),Q(c.r,false));" :
                $$"""
    YPlane[id.xy]=Q(Luma(c),false);
    if(id.x%{{sx}}==0&&id.y%{{sy}}==0)
    {
        float cb=0,cr=0;
        [unroll]for(uint dy=0;dy<{{sampleHeight}};dy++)[unroll]for(uint dx=0;dx<{{sampleWidth}};dx++)
        {float3 q=Encoded.Load(int3(id.xy+uint2(dx,dy),0)).rgb;float y=Luma(q);cb+=(q.b-y)/(2*(1-{{kb}}));cr+=(q.r-y)/(2*(1-{{kr}}));}
        UVPlane[id.xy/uint2({{sx}},{{sy}})]=uint2(Q(cb/{{sampleWidth * sampleHeight}}.0,true),Q(cr/{{sampleWidth * sampleHeight}}.0,true));
    }
""";
            return $$"""
cbuffer C : register(b0) { uint Width; uint Height; uint Profile; uint Padding; float White; float Peak; float Knee; float HlgGamma; };
Texture2D<float4> Encoded : register(t0);
RWTexture2D<uint> YPlane : register(u0);
RWTexture2D<uint2> UVPlane : register(u1);
float Luma(float3 c){return {{kr}}*c.r+{{kg}}*c.g+{{kb}}*c.b;}
float RoundEven(float x){float whole=floor(x),fraction=x-whole;if(fraction<.5)return whole;if(fraction>.5)return whole+1;return (((uint)whole&1)==0)?whole:whole+1;}
uint PackCode(float code,float offset,float lo,float hi){return (uint)RoundEven(isnan(code)?offset:clamp(code,lo,hi));}
uint Q(float value,bool chroma){float code=(chroma?{{cOffset}}.0:{{yOffset}}.0)+(chroma?{{cScale}}.0:{{yScale}}.0)*value;return PackCode(code,chroma?{{cOffset}}.0:{{yOffset}}.0,{{minimum}}.0,chroma?{{cMaximum}}.0:{{yMaximum}}.0)<<{{shift}};}
[numthreads(8,8,1)]
void Pack(uint3 id : SV_DispatchThreadID)
{
    if(id.x>=Width||id.y>=Height)return;
    float3 c=Encoded.Load(int3(id.xy,0)).rgb;
    {{packing}}
}
""";
        }

        internal const string SdrSource = """
cbuffer Dimensions : register(b0) { uint Width; uint Height; uint Padding0; uint Padding1; };
Texture2D<float4> Encoded : register(t0);
RWTexture2D<uint> YPlane : register(u0);
RWTexture2D<uint2> UVPlane : register(u1);
float Luma(float3 c){return 0.2126*c.r+0.7152*c.g+0.0722*c.b;}
float RoundEven(float x){float whole=floor(x);float fraction=x-whole;if(fraction<0.5)return whole;if(fraction>0.5)return whole+1.0;return (((uint)whole&1)==0)?whole:whole+1.0;}
uint PackCode(float code,float offset,float lo,float hi){return (uint)RoundEven(isnan(code)?offset:clamp(code,lo,hi));}
uint Quantize(float value,float offset,float scale,float lo,float hi){return PackCode(offset+scale*value,offset,lo,hi);}
[numthreads(8,8,1)]
void Pack(uint3 id : SV_DispatchThreadID)
{
    if(id.x>=Width||id.y>=Height)return;
    float3 c=Encoded.Load(int3(id.xy,0)).rgb;float y=Luma(c);YPlane[id.xy]=Quantize(y,16.0,219.0,16.0,235.0);
    if((id.x&1)==0&&(id.y&1)==0)
    {
        float cb=0.0,cr=0.0;
        [unroll] for(uint dy=0;dy<2;dy++) [unroll] for(uint dx=0;dx<2;dx++)
        { float3 q=Encoded.Load(int3(id.xy+uint2(dx,dy),0)).rgb;float qy=Luma(q);cb+=(q.b-qy)/(2.0*(1.0-0.0722));cr+=(q.r-qy)/(2.0*(1.0-0.2126)); }
        UVPlane[id.xy/2]=uint2(Quantize(cb/4.0,128.0,224.0,16.0,240.0),Quantize(cr/4.0,128.0,224.0,16.0,240.0));
    }
}
""";
        internal const string P010Source = """
cbuffer C : register(b0) { uint Width; uint Height; uint Profile; uint Padding; float White; float Peak; float Knee; float HlgGamma; };
Texture2D<float4> Encoded : register(t0);
RWTexture2D<uint> YPlane : register(u0);
RWTexture2D<uint2> UVPlane : register(u1);
float Luma(float3 c){return dot(c,float3(.2627,.6780,.0593));}
float RoundEven(float x){float whole=floor(x),fraction=x-whole;if(fraction<.5)return whole;if(fraction>.5)return whole+1;return (((uint)whole&1)==0)?whole:whole+1;}
uint PackCode(float code,float offset,float lo,float hi){return (uint)RoundEven(isnan(code)?offset:clamp(code,lo,hi));}
uint Q(float value,float offset,float scale,float lo,float hi){return PackCode(offset+scale*value,offset,lo,hi)<<6;}
[numthreads(8,8,1)]
void Pack(uint3 id : SV_DispatchThreadID)
{
    if(id.x>=Width||id.y>=Height)return;
    float3 c=Encoded.Load(int3(id.xy,0)).rgb;YPlane[id.xy]=Q(Luma(c),64,876,64,940);
    if((id.x&1)==0&&(id.y&1)==0)
    {
        float cb=0,cr=0;
        [unroll]for(uint dy=0;dy<2;dy++)[unroll]for(uint dx=0;dx<2;dx++)
        {float3 q=Encoded.Load(int3(id.xy+uint2(dx,dy),0)).rgb;float y=Luma(q);cb+=(q.b-y)/(2*(1-.0593));cr+=(q.r-y)/(2*(1-.2627));}
        UVPlane[id.xy/2]=uint2(Q(cb/4,512,896,64,960),Q(cr/4,512,896,64,960));
    }
}
[numthreads(1,1,1)]
void TieQuant(uint3 id : SV_DispatchThreadID)
{
    UVPlane[uint2(0,0)]=uint2(Q((100.5-64)/876,64,876,64,940),Q((101.5-64)/876,64,876,64,940));
    UVPlane[uint2(1,0)]=uint2(Q((500.5-512)/896,512,896,64,960),Q((501.5-512)/896,512,896,64,960));
}
""";
    }
}
