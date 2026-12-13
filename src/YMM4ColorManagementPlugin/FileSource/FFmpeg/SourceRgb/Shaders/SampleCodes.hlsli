// フィルターを通していない UNorm サンプルからコンテナーの整数値を復元する。
uint3 Ymm4RestoreUnormCode(float3 value, float containerMax)
{
    return (uint3)round(value * containerMax);
}

// 上位ビットに揃えたサンプルの未使用下位ビットを、レンジ展開前に落とす。
uint3 Ymm4ReadUnormCode(float3 value, float containerMax, uint rightShift)
{
    return Ymm4RestoreUnormCode(value, containerMax) >> rightShift;
}
