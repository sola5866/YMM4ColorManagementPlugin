// Y′CbCr のレンジを展開し、色差から符号化済みの素材 RGB を復元する。
float3 Ymm4ReconstructYuv(float3 codes, float2 offsets, float2 ranges, float3 weights, float2 gains)
{
    precise float y = (codes.x - offsets.x) / ranges.x;
    precise float cb = (codes.y - offsets.y) / ranges.y;
    precise float cr = (codes.z - offsets.y) / ranges.y;
    precise float r = y + gains.x * cr;
    precise float b = y + gains.y * cb;
    precise float g = (y - weights.x * r - weights.y * b) / weights.z;
    return float3(r, g, b);
}

// 3 種類の YUV レイアウトで同じ定数バッファーを使う。
float3 Ymm4ReconstructDecodedYuv(float3 codes)
{
    float2 offsets = float2(LumaCodeOffset, ChromaCodeOffset);
    float2 ranges = float2(LumaCodeRange, ChromaCodeRange);
    float3 weights = float3(Kr, Kb, Kg);
    float2 gains = 2.0 * (1.0 - float2(Kr, Kb));
    return Ymm4ReconstructYuv(codes, offsets, ranges, weights, gains);
}
