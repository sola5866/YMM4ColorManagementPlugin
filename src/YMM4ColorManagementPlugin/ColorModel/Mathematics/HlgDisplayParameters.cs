#if YMM4_CST_STANDALONE
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
#else
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
#endif
{
    /// <summary>表示ピーク輝度から HLG OOTF に使うシステムガンマを求めます。</summary>
    internal static class HlgDisplayParameters
    {
        public static double SystemGammaFromPeak(double peakNits)
        {
            if (!double.IsFinite(peakNits) || peakNits <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(peakNits));
            }
            // 表示ピークが 1000 nit のときに基準のガンマ 1.2 になる。
            var gamma = 1.2 + .42 * Math.Log10(peakNits / 1000);
            if (!double.IsFinite(gamma) || gamma <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(peakNits));
            }

            return gamma;
        }
    }
}
