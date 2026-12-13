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
            // 各入力の復号処理が乗算済みアルファを扱い、黒の上に合成した線形 RGB を返す。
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
