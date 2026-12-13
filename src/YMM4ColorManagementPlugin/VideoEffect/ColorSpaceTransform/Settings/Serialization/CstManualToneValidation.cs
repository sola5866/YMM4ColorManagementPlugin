using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization
{
    // 保存時と編集中の警告にも描画と同じ FP32 の判定を使う。
    internal static class CstManualToneValidation
    {
        internal static string? ClipError(double outputNits)
        {
            MobiusToneMappingPlan.TryCreateRgbClip(outputNits, out _, out var error);
            return error;
        }

        internal static string? MobiusError(double peakNits, double outputNits, double kneeNits,
            double scale, double channelMix)
        {
            MobiusToneMappingPlan.TryCreate(peakNits, outputNits, kneeNits, scale, channelMix, out _, out var error);
            return error;
        }
    }
}
