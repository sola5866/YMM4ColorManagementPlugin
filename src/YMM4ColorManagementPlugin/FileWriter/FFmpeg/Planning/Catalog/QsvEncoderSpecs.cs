using System.Collections.Immutable;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal static class QsvEncoderSpecs
    {
        private static readonly ImmutableArray<string> Speeds = ["veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];
        private static readonly QualitySpec Icq = new(1, 51, 18, IntegerOnly: true);
        private static readonly QualitySpec ModernQuality = new(0, 63, 30, IntegerOnly: true);

        internal static readonly ImmutableArray<EncoderDescriptor> Items =
        [
            new("qsv", "libx264", "h264_qsv", EncoderArgumentKind.Qsv, EncoderPixels.Hardware420EightBit,
                ["icq", "vbr", "cbr"], Icq, "-global_quality", Speeds, "medium", BFrameSpec.Standard, EncoderFilter.H264Chroma),
            new("qsv", "libx265", "hevc_qsv", EncoderArgumentKind.Qsv, EncoderPixels.Hardware420,
                ["icq", "vbr", "cbr"], Icq, "-global_quality", Speeds, "medium", BFrameSpec.Standard, EncoderFilter.HevcChroma),
            new("qsv", "av1", "av1_qsv", EncoderArgumentKind.Qsv, EncoderPixels.Hardware420,
                ["vbr", "cbr"], ModernQuality, "-global_quality", Speeds, "medium", BFrameSpec.Automatic, EncoderFilter.Av1),
            new("qsv", "vp9", "vp9_qsv", EncoderArgumentKind.Qsv, EncoderPixels.Hardware420,
                ["vbr", "cbr"], ModernQuality, "-global_quality", Speeds, "medium", BFrameSpec.Automatic,
                EncoderFilter.Vp9, EncoderProfileFormat.Vp9Named)
        ];
    }
}
