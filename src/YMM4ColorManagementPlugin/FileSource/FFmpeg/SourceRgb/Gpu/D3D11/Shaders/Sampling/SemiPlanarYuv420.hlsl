// 輝度面と色差面を別々に読み、4:2:0 の復号面から素材 RGB を復元する。

Texture2D<float> Ymm4EncodingInput : register(t0);
Texture2D<float2> ChromaPlane : register(t1);

float4 Ymm4LoadDecodedSurface(uint2 pixel)
{
    // DXGI が値を保証しない上位ビット揃えの下位ビットを、レンジ展開前に落とす。
    float yCode = floor(round(saturate(Ymm4EncodingInput.Load(int3(pixel, 0)))
        * SampleCodeScale) / SampleCodeDivisor);
    // 色差が下寄せの場合は輝度の前行を基準にする。先頭行は 0 のまま扱う。
    uint chromaY = SamplingPadding.x != 0 && pixel.y > 0 ? pixel.y - 1 : pixel.y;
    uint2 chromaPixel = uint2(pixel.x / HorizontalSubsampling, chromaY / VerticalSubsampling);
    float2 uvCode = floor(round(saturate(ChromaPlane.Load(int3(chromaPixel, 0)))
        * SampleCodeScale) / SampleCodeDivisor);
    float3 encodedRgb = Ymm4ReconstructDecodedYuv(float3(yCode, uvCode));
    return float4(encodedRgb, 1.0);
}
