// 色体積へ写像した線形 BT.2020 と、入力・色度・ピークを調整した倍率を返す。
using System.Numerics;

namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal readonly record struct PreviewColorVolumeMappingResult(
        Vector3 LinearBt2020,
        double InputConditioningScale,
        double ChromaScale,
        double SignalPeakScale,
        bool Success,
        string Reason);
}
