// パックされた Y′CbCr の並びをそろえ、レンジ展開と行列変換で素材 RGB を復元する。

Texture2D<float4> Ymm4EncodingInput : register(t0);

float4 Ymm4LoadDecodedSurface(uint2 pixel)
{
    float3 normalized;
    if (SamplingPadding.y == 1.0)
    {
        // YUY2、Y210、Y216 は 1 ビュー画素に Y0、U、Y1、V が並ぶ。
        float4 pair = saturate(Ymm4EncodingInput.Load(int3(uint2(pixel.x / 2, pixel.y), 0)));
        normalized = float3((pixel.x & 1) == 0 ? pair.r : pair.b, pair.g, pair.a);
    }
    else if (SamplingPadding.y == 2.0)
    {
        // AYUV の RGBA は V、U、Y、X の順で並ぶ。色の復元に使うのは V、U、Y の 3 成分。
        float4 sample = saturate(Ymm4EncodingInput.Load(int3(pixel, 0)));
        normalized = float3(sample.b, sample.g, sample.r);
    }
    else
    {
        // Y410 と Y416 の RGBA は U、Y、V、X の順で並ぶ。色の復元に使うのは U、Y、V の 3 成分。
        float4 sample = saturate(Ymm4EncodingInput.Load(int3(pixel, 0)));
        normalized = float3(sample.g, sample.r, sample.b);
    }
    // 上位ビット揃えの形式ではレンジを展開する前に未使用の下位ビットを落とす。
    float3 codes = floor(round(normalized * SampleCodeScale) / SampleCodeDivisor);
    float3 encodedRgb = Ymm4ReconstructDecodedYuv(codes);
    return float4(encodedRgb, 1.0);
}
