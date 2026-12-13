using System.Globalization;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 固定サンプラーで読み取った素材 RGB を検証し、符号化済み FP32 として出力する。
    internal static class SourceRgbShaderSource
    {
        internal static string Opaque(string declarations, string load, float? minimum = null, float? maximum = null)
        {
            static string N(float value) => value.ToString("R", CultureInfo.InvariantCulture);
            var domain = minimum is { } low && maximum is { } high ? "else if(inputValue.a>0.0 && (any(inputValue.rgb/inputValue.a < " + N(low) + ") || any(inputValue.rgb/inputValue.a > " + N(high) + ")))reason=16u;" : "";
            return $$"""
    {{declarations}}
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    precise float4 inputValue={{load}};
    uint reason=0u;
    if(!all(isfinite(inputValue)))reason=1u;
    else if(inputValue.a<0.0 || inputValue.a>1.0)reason=2u;
    else if(inputValue.a==0.0 && any(inputValue.rgb!=0.0))reason=4u;
    {{domain}}
    uint previous;
    if(reason!=0u)InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],reason,previous);
    Ymm4EncodingOutput[id.xy]=reason==0u?inputValue:0.0;
}
""";
        }
    }
}
