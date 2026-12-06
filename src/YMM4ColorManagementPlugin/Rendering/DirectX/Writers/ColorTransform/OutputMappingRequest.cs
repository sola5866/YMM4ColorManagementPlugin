#if YMM4_WRITER_STANDALONE

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform
#endif
{

    /// <summary>Writer が所有する変更不可の選択値です。Rendering は CST を参照せずに共通の数値計画を解決します。</summary>
    internal sealed record OutputMappingRequest(string Tone = "clip", string Gamut = "clip", bool Automatic = true,
        double InputPeakNits = 1000, double OutputPeakNits = 100, double KneeNits = 50,
        double ExposureEv = 0, double HighlightSaturationPercent = 100, double ClippingNits = 100,
        double CompressionStartPercent = 80)
    {
        public void Validate()
        {
            static bool In(double x, double min, double max) => double.IsFinite(x) && x >= min && x <= max;
            if (Tone is not "clip" and not "mobius" || Gamut is not "clip" and not "luminance-soft"
                || Tone == "mobius" && !In(InputPeakNits, .001, 10000)
                || !Automatic && (Tone == "clip" ? !In(ClippingNits, 0, 10000)
                    : !In(OutputPeakNits, 0, 10000) || !In(KneeNits, 0, 10000) || !In(ExposureEv, -16, 16) || !In(HighlightSaturationPercent, 0, 100))
                || Gamut == "luminance-soft" && !In(CompressionStartPercent, 0, 99))
            {
                throw new ArgumentException("Unsupported output mapping method or parameter.");
            }
        }
    }
}
