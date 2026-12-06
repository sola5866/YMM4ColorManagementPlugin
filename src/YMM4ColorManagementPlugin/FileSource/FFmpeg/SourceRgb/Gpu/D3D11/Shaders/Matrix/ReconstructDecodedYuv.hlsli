// D3D11VA の定数バッファーを、共有のレンジ展開・行列変換につなぐ。
float3 Ymm4ReconstructDecodedYuv(float3 codes)
{
    float2 offsets = float2(LumaCodeOffset, ChromaCodeOffset);
    float2 ranges = float2(LumaCodeRange, ChromaCodeRange);
    float3 weights = float3(Kr, Kb, Kg);
    float2 gains = 2.0 * (1.0 - float2(Kr, Kb));
    return Ymm4ReconstructYuv(codes, offsets, ranges, weights, gains);
}
