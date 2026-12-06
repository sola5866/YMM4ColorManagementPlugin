#if YMM4_WRITER_STANDALONE

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
#endif
{

    // Writer の標準経路とカラーマネジメント経路で、配信用の範囲を確定して符号化する GPU 処理を共有する。
    internal static class BoundedOutputShaderBody
    {
        internal static string Build(string source, string matrix, string encode, string decode, string storage, string bypass = "")
        {
            // FP32 の行列・曲線計算を丸めた際の小さな範囲超過は、境界値に戻す。
            // アルファ乗算済み RGB は黒の上に合成した値として使える。アルファで割らない。
            // 符号化後の FP32 成分を格納する。最終的な整数コードの範囲はパッキング側が決める。
            return source + GamutMappingShaderSource.PointOperation + $$"""
cbuffer C : register(b0)
{
    uint Width; uint Height; uint ToneMode; uint GamutMode;
    float White; float Peak; float HlgGamma; float GamutStart;
    float TonePeak; float ToneOutput; float ToneKnee; float ToneScale;
    float ToneCoefficient; float ChannelMix; float Pad0; float Pad1;
    float4 GamutLuma;
};
Texture2D<float4> Source : register(t0);
RWTexture2D<float4> Encoded : register(u0);
RWTexture2D<uint> Validation : register(u1);
void Fail(uint2 pixel,uint flag){uint prior;InterlockedOr(Validation[uint2(0,0)],flag,prior);Encoded[pixel]=float4(0,0,0,1);}

bool CheckRange(inout float3 x,float upper,float tolerance)
{
    if(any(!isfinite(x))||any(x < -tolerance)||any(x > upper+tolerance))return false;
    x=float3(x.r<0?0:x.r>upper?upper:x.r,x.g<0?0:x.g>upper?upper:x.g,x.b<0?0:x.b>upper?upper:x.b);
    return true;
}
float ToneCurve(float x)
{
    if(ToneMode==1 || ToneMode==3)return min(x,ToneOutput);
    if(x>=TonePeak)return ToneOutput;
    if(x<=ToneKnee)return x;
    float h=x-ToneKnee,c=ToneOutput-ToneKnee;
    return ToneKnee+(h<c?h/(1+ToneCoefficient*(h/c)):c/(c/h+ToneCoefficient));
}
float3 MapTone(float3 x)
{
    x*=ToneScale;
    if(ToneMode==0)return x;
    if(ToneMode==3)return clamp(x,0,ToneOutput);
    float m=max(x.r,max(x.g,x.b));
    float3 ratio=m>0?x*(ToneCurve(m)/m):x;
    float3 channels=float3(ToneCurve(x.r),ToneCurve(x.g),ToneCurve(x.b));
    return lerp(ratio,channels,ChannelMix);
}
[numthreads(8,8,1)]
void Transform(uint3 id : SV_DispatchThreadID)
{
    if(id.x>=Width||id.y>=Height)return;
    float4 p=Source.Load(int3(id.xy,0));
    {{bypass}}
    {{decode}}

    float3 n=mul({{matrix}},p.rgb);
    n=MapTone(n);
    n=MapOutputGamut(n,GamutLuma.xyz,GamutStart,Peak/100.0,GamutMode);
    {{encode}}

    float3 stored={{storage}};
    Encoded[id.xy]=float4(stored,1);
}
""";
        }
    }
}
