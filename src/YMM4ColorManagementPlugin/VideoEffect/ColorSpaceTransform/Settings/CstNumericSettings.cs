
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings
{
    internal static class CstNumericSettings
    {
        // 画面、API、JSON の読み込みで使う手動値の範囲をまとめる。
        // 編集時の非有限値や入力途中の値は前回の値を保ち、確定した有限値は範囲内に丸める。
        internal static (double Minimum, double Maximum) NumericRange(string property) => property switch
        {
            nameof(ColorSpaceTransformVideoEffect.SceneWhiteNits) => (1, 1000),
            nameof(ColorSpaceTransformVideoEffect.InputWhiteNits) or nameof(ColorSpaceTransformVideoEffect.OutputWhiteNits) => (1, 10000),
            nameof(ColorSpaceTransformVideoEffect.InputLinearUnitNits) or nameof(ColorSpaceTransformVideoEffect.OutputLinearUnitNits) or nameof(ColorSpaceTransformVideoEffect.InputPqPeakNits) or nameof(ColorSpaceTransformVideoEffect.ToneInputPeakNits) => (.001, 10000),
            nameof(ColorSpaceTransformVideoEffect.InputHlgPeakNits) or nameof(ColorSpaceTransformVideoEffect.OutputHlgPeakNits) => (10, 10000),
            nameof(ColorSpaceTransformVideoEffect.InputHlgSystemGamma) or nameof(ColorSpaceTransformVideoEffect.OutputHlgSystemGamma) => (.5, 2),
            nameof(ColorSpaceTransformVideoEffect.SourceGamma) or nameof(ColorSpaceTransformVideoEffect.DestinationGamma) => (1, 4),
            nameof(ColorSpaceTransformVideoEffect.ToneExposure) => (-16, 16),
            nameof(ColorSpaceTransformVideoEffect.ToneScale) => (1d / 65536, 65536),
            nameof(ColorSpaceTransformVideoEffect.ToneChannelMixPercent) or nameof(ColorSpaceTransformVideoEffect.ToneHighlightSaturation) => (0, 100),
            nameof(ColorSpaceTransformVideoEffect.GamutCompressionStartPercent) => (0, 99),
            nameof(ColorSpaceTransformVideoEffect.OutputPqPeakNits) or nameof(ColorSpaceTransformVideoEffect.ToneOutputPeakNits) or nameof(ColorSpaceTransformVideoEffect.ClippingLuminanceNits) or nameof(ColorSpaceTransformVideoEffect.ToneKneeNits) => (0, 10000),
            _ => throw new ArgumentException("cst-numeric-property-unknown", nameof(property))
        };
        internal static double BoundNumeric(string property, double value, double previous)
        {
            if (!double.IsFinite(value))
            {
                return previous;
            }

            var range = NumericRange(property);
            return Math.Clamp(value, range.Minimum, range.Maximum);
        }
    }
}
