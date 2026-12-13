using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>保存された自動指定を今回の納品ピークで解決し、両入力経路で同じ数値を使います。</summary>
    internal static class OutputMappingProjection
    {
        internal static ColorMapping ResolveOutputMapping(this OutputMappingSettings m, double deliveryPeak)
        {
            var clip = m.Tone.Clip;
            var mobius = m.Tone.Mobius;
            double target = mobius.Automatic ? deliveryPeak : mobius.TargetPeakNits ?? deliveryPeak;
            var tone = m.Tone.Method == "clip"
                ? ToneMapping.RgbClip(clip.Automatic ? deliveryPeak : clip.ClippingLuminanceNits)
                : ToneMapping.Mobius(mobius.InputPeakNits, target,
                    mobius.Automatic ? MobiusMappingSettings.AutomaticKnee(target) : mobius.Knee ?? MobiusMappingSettings.AutomaticKnee(target),
                    mobius.ExposureEv ?? MobiusMappingSettings.AutomaticExposureEv,
                    mobius.HighlightSaturation ?? MobiusMappingSettings.AutomaticHighlightSaturation);
            var gamut = m.Gamut.Method == "clip" ? GamutMapping.RgbClip
                : GamutMapping.LuminancePreservingSoftCompression(m.Gamut.SoftCompression.StartPercent);
            return new(tone, gamut);
        }
    }
}
