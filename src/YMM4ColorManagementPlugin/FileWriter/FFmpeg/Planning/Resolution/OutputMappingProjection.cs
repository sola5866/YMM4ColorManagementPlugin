
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>選んだトーン方式と色域圧縮の開始点を GPU 変換用の要求に写します。</summary>
    internal static class OutputMappingProjection
    {
        internal static OutputMappingRequest ResolveOutputMapping(this OutputMappingSettings m, double deliveryPeak)
        {
            var tone = m.Tone;
            double compressionStart = m.Gamut.SoftCompression.StartPercent;
            if (tone.Method == "clip")
            {
                return new(tone.Method, m.Gamut.Method, tone.Clip.Automatic,
                    ClippingNits: tone.Clip.ClippingLuminanceNits, CompressionStartPercent: compressionStart);
            }

            var mobius = tone.Mobius;
            double target = mobius.TargetPeakNits ?? deliveryPeak;
            return new(tone.Method, m.Gamut.Method, mobius.Automatic, mobius.InputPeakNits, target,
                mobius.Knee ?? MobiusMappingSettings.AutomaticKnee(target),
                mobius.ExposureEv ?? MobiusMappingSettings.AutomaticExposureEv,
                mobius.HighlightSaturation ?? MobiusMappingSettings.AutomaticHighlightSaturation,
                CompressionStartPercent: compressionStart);
        }
    }
}
