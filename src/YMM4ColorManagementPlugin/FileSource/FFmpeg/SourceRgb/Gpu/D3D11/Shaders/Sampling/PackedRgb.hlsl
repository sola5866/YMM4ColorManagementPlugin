// パックされた RGB の UNORM 値を整数コードに戻し、レンジ展開した素材 RGB を返す。

Texture2D<float4> Ymm4EncodingInput : register(t0);

float4 Ymm4LoadDecodedSurface(uint2 pixel)
{
    float3 codes = round(saturate(Ymm4EncodingInput.Load(int3(pixel, 0)).rgb)
        * SampleCodeScale);
    float3 encodedRgb = ExpandRgbRange(codes);
    return float4(encodedRgb, 1.0);
}
