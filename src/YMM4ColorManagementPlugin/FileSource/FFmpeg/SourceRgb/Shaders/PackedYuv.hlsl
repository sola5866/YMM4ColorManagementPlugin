// パックされた UNorm サンプルから Y′、Cb、Cr のコード値を読む。

Texture2D<float4> Ymm4EncodingInput : register(t0);

uint3 Ymm4LoadSampleCodes(uint2 pixel)
{
    float3 normalized;
    if (PackingKind == 1)
    {
        // YUY2、Y210、Y216 は 1 ビュー画素に Y0、U、Y1、V が並ぶ。
        float4 pair = Ymm4EncodingInput.Load(int3(uint2(pixel.x / 2, pixel.y), 0));
        normalized = float3((pixel.x & 1) == 0 ? pair.r : pair.b, pair.g, pair.a);
    }
    else if (PackingKind == 2)
    {
        // AYUV の RGBA は V、U、Y、X の順で並ぶ。色の復元に使うのは V、U、Y の 3 成分。
        float4 sample = Ymm4EncodingInput.Load(int3(pixel, 0));
        normalized = float3(sample.b, sample.g, sample.r);
    }
    else
    {
        // Y410 と Y416 の RGBA は U、Y、V、X の順で並ぶ。色の復元に使うのは U、Y、V の 3 成分。
        float4 sample = Ymm4EncodingInput.Load(int3(pixel, 0));
        normalized = float3(sample.g, sample.r, sample.b);
    }
    return Ymm4ReadUnormCode(normalized, SampleCodeScale, SampleRightShift);
}
