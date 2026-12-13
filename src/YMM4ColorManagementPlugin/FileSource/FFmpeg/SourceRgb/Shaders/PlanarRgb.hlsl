// UInt の 3 平面から R、G、B の下位ビット揃えのコード値を読む。
Texture2D<uint> RedPlane : register(t0);
Texture2D<uint> GreenPlane : register(t1);
Texture2D<uint> BluePlane : register(t2);

uint3 Ymm4LoadSampleCodes(uint2 pixel)
{
    int3 location = int3(pixel, 0);
    return uint3(RedPlane.Load(location), GreenPlane.Load(location), BluePlane.Load(location));
}
