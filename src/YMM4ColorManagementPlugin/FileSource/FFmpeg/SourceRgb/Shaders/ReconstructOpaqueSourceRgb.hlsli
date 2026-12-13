// 整数コードから乗算済みの Source RGB を再構成し、公開 FP32 面に書き込む。
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);

[numthreads(8, 8, 1)]
void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= OutputWidth || id.y >= OutputHeight)
    {
        return;
    }

#if defined(YMM4_STRAIGHT_ALPHA)
    uint4 codes = Ymm4LoadColorAndAlphaCodes(id.xy);
    float alphaCode = float(codes.a);
    precise float alpha = 1.0;
    // 最大コードは、GPU の逆数演算で丸め誤差を生じないよう 1 を直接使う。
    [branch]
    if (AlphaCodeMaximum > 0.0 && alphaCode != AlphaCodeMaximum)
    {
        alpha = alphaCode / max(AlphaCodeMaximum, 1.0);
    }

    precise float3 rgb = Ymm4ReconstructSourceRgb(float3(codes.rgb));
    // アルファは RGB のレンジ展開と行列変換の後で一度だけ乗算する。完全透明は符号も含めて 0 にそろえる。
    precise float4 value = float4(alpha == 0.0 ? float3(0.0, 0.0, 0.0) : rgb * alpha, alpha);
#else
    precise float4 value = float4(Ymm4ReconstructSourceRgb(float3(Ymm4LoadSampleCodes(id.xy))), 1.0);
#endif

    // 構成証明で確定した画素の条件を診断時だけ検査する。通常は u1 にアクセスしない。
    [branch]
    if (ValidatePixels != 0u)
    {
        uint reason = 0u;
        if (!all(isfinite(value)))
        {
            reason = 1u;
        }
        else if (value.a < 0.0 || value.a > 1.0)
        {
            reason = 2u;
        }
        else if (value.a == 0.0 && any(value.rgb != 0.0))
        {
            reason = 4u;
        }
        else if (any(abs(value.rgb) >= 4.0))
        {
            reason = 16u;
        }

        if (reason != 0u)
        {
            InterlockedOr(Ymm4EncodingValidation[uint2(0, 0)], reason);
            value = 0.0;
        }
    }

    Ymm4EncodingOutput[id.xy] = value;
}
