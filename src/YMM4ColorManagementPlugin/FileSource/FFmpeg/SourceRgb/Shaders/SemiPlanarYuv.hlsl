// UNorm の輝度面と UV 面から Y′、Cb、Cr のコード値を読む。
Texture2D<float> LumaPlane : register(t0);
Texture2D<float2> ChromaPlane : register(t1);

uint3 Ymm4LoadSampleCodes(uint2 pixel)
{
    float y = LumaPlane.Load(int3(pixel, 0));
    float2 uv = ChromaPlane.Load(int3(Ymm4ChromaPosition(pixel), 0));
    return Ymm4ReadUnormCode(float3(y, uv), SampleCodeScale, SampleRightShift);
}
