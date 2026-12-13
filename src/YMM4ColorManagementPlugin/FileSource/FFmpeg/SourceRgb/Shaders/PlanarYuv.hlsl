// UInt の平面から Y′、Cb、Cr と、存在する場合はアルファの下位ビット揃えのコード値を読む。
Texture2D<uint> LumaPlane : register(t0);
Texture2D<uint> ChromaBluePlane : register(t1);
Texture2D<uint> ChromaRedPlane : register(t2);
Texture2D<uint> AlphaPlane : register(t3);

uint4 Ymm4LoadColorAndAlphaCodes(uint2 pixel)
{
    int3 chroma = int3(Ymm4ChromaPosition(pixel), 0);
    int3 position = int3(pixel, 0);
    uint alpha = 0u;
    // 不透明 YUV では t3 を束縛しない。YUVA444 のアルファは色差位置の補正を行わない。
    [branch]
    if (AlphaCodeMaximum > 0.0)
    {
        alpha = AlphaPlane.Load(position);
    }

    return uint4(LumaPlane.Load(position), ChromaBluePlane.Load(chroma), ChromaRedPlane.Load(chroma), alpha);
}
