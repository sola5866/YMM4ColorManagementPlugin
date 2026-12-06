using System.Globalization;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 固定の素材サンプラーはレンジ展開と行列変換を行う。素材の符号化済み RGB は FP32 のまま保持し、
    // 作業カラースペースへの復号は後段で行う。
    internal static class SourceRgbShaderSource
    {
        // コード値の読み方は入力側が決める。レンジ展開と行列変換は素材の伝達関数を保つ。
        internal const string YuvToRgb = """
float3 Ymm4ReconstructYuv(float3 codes, float2 offsets, float2 ranges, float3 weights, float2 gains)
{
    precise float y = (codes.x - offsets.x) / ranges.x;
    precise float cb = (codes.y - offsets.y) / ranges.y;
    precise float cr = (codes.z - offsets.y) / ranges.y;
    precise float r = y + gains.x * cr;
    precise float b = y + gains.y * cb;
    precise float g = (y - weights.x * r - weights.y * b) / weights.z;
    return float3(r, g, b);
}
""" + "\n";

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
        internal static string Packed(bool limited, float? minimum = null, float? maximum = null) => Opaque("Texture2D<float4> Ymm4EncodingInput : register(t0);",
            limited ? "float4((Ymm4EncodingInput.Load(int3(id.xy,0)).rgb*255.0-16.0)/219.0,1.0)" : "Ymm4EncodingInput.Load(int3(id.xy,0))", minimum, maximum);
        internal static string PlanarRgb(int bits, bool limited, float? minimum = null, float? maximum = null)
        {
            if (bits is not (8 or 10 or 12))
            {
                throw new ArgumentOutOfRangeException(nameof(bits));
            }

            var value = "float3(Ymm4EncodingInput.Load(int3(id.xy,0)),Ymm4EncodingGreen.Load(int3(id.xy,0)),Ymm4EncodingBlue.Load(int3(id.xy,0)))";
            var scale = 1 << (bits - 8);
            return Opaque("Texture2D<uint> Ymm4EncodingInput : register(t0);\nTexture2D<uint> Ymm4EncodingGreen : register(t1);\nTexture2D<uint> Ymm4EncodingBlue : register(t2);",
                limited ? $"float4(({value}-{16 * scale}.0)/{219 * scale}.0,1.0)" : $"float4({value}/{(1 << bits) - 1}.0,1.0)", minimum, maximum);
        }
        internal static string Yuv(int bits, int horizontal, int vertical, bool bottom, bool limited, double kr, double kb, bool interleaved = false, float? minimum = null, float? maximum = null)
        {
            if (bits is not (8 or 10 or 12))
            {
                throw new ArgumentOutOfRangeException(nameof(bits));
            }

            if ((horizontal, vertical) is not ((2, 2) or (2, 1) or (1, 1)) || bottom && vertical != 2)
            {
                throw new ArgumentException("Invalid chroma reconstruction.");
            }

            if (!double.IsFinite(kr) || !double.IsFinite(kb) || kr <= 0 || kb <= 0 || kr + kb >= 1)
            {
                throw new ArgumentOutOfRangeException(nameof(kr));
            }

            static string N(double x) => x.ToString("R", CultureInfo.InvariantCulture);
            var scale = 1 << (bits - 8);
            var shift = interleaved && bits == 10 ? 6 : 0;
            var chroma = interleaved ? "Texture2D<uint2> Ymm4EncodingUv : register(t1);" : "Texture2D<uint> Ymm4EncodingCb : register(t1);\nTexture2D<uint> Ymm4EncodingCr : register(t2);";
            var cb = interleaved ? "Ymm4EncodingUv.Load(int3(chroma,0)).x" : "Ymm4EncodingCb.Load(int3(chroma,0))";
            var cr = interleaved ? "Ymm4EncodingUv.Load(int3(chroma,0)).y" : "Ymm4EncodingCr.Load(int3(chroma,0))";
            return Opaque(YuvToRgb + $$"""
Texture2D<uint> Ymm4EncodingInput : register(t0);
    {{chroma}}
float4 Ymm4EncodingLoadYuv(uint2 location)
{
    uint2 chroma=uint2(location.x/{{horizontal}}u,{{(bottom ? "(location.y==0u?0u:location.y-1u)" : "location.y")}}/{{vertical}}u);
    float3 codes = float3(Ymm4EncodingInput.Load(int3(location,0))>>{{shift}}u, {{cb}}>>{{shift}}u, {{cr}}>>{{shift}}u);
    float2 offsets = float2({{(limited ? 16 * scale : 0)}}.0, {{128 * scale}}.0);
    float2 ranges = float2({{(limited ? 219 * scale : (1 << bits) - 1)}}.0, {{(limited ? 224 * scale : (1 << bits) - 1)}}.0);
    float3 weights = float3({{N(kr)}}, {{N(kb)}}, {{N(1 - kr - kb)}});
    float2 gains = float2({{N(2 * (1 - kr))}}, {{N(2 * (1 - kb))}});
    return float4(Ymm4ReconstructYuv(codes, offsets, ranges, weights, gains), 1.0);
}
""", "Ymm4EncodingLoadYuv(id.xy)", minimum, maximum);
        }
    }
}
