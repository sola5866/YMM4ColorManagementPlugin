// DXGI ビューが R、G、B、A 順に返す UNorm 値を各成分の整数コードに戻す。

Texture2D<float4> Ymm4EncodingInput : register(t0);

uint4 Ymm4LoadColorAndAlphaCodes(uint2 pixel)
{
    float4 texel = Ymm4EncodingInput.Load(int3(pixel, 0));
    uint3 rgb = Ymm4RestoreUnormCode(texel.rgb, SampleCodeScale);
    // X2BGR10 は AlphaCodeMaximum が 0 のため、ビューの第 4 成分をアルファに使わない。
    uint alpha = (uint)round(texel.a * AlphaCodeMaximum);
    return uint4(rgb, alpha);
}
