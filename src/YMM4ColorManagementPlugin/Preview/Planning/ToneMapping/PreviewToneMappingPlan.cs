// 合成後のトーンマッピングで使う手法、ピーク輝度、色体積、出力倍率と適用可否を保持する。
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using System.Globalization;

namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal sealed record PreviewToneMappingPlan(
        bool Apply,
        string OperatorId,
        double SourcePeakNits,
        double TargetPeakNits,
        PreviewToneMappingAlgorithmKind Algorithm,
        Bt2390ToneMappingParameters Parameters,
        TargetColorVolumeDescriptor? TargetColorVolume,
        string GenerationKey,
        string Reason,
        float OutputScale = 1f);
}
