// 各コード値からオフセットを引き、レンジ幅で割る。規定範囲を外れた値も保持する。
float3 ExpandRgbRange(float3 codes)
{
    return (codes - LumaCodeOffset) / LumaCodeRange;
}
