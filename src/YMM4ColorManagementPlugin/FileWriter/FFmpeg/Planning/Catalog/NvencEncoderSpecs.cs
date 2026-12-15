using System.Collections.Immutable;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal static class NvencEncoderSpecs
    {
        private static readonly ImmutableArray<string> Speeds = ["p1", "p2", "p3", "p4", "p5", "p6", "p7"];
        private static readonly QualitySpec Cq = new(0, 51, 18, IntegerOnly: false, ExcludeZero: true);

        internal static readonly ImmutableArray<EncoderDescriptor> Items =
        [
            new("nvenc", "libx264", "h264_nvenc", EncoderArgumentKind.Nvenc, EncoderPixels.Hardware420EightBit,
                ["cq", "vbr", "cbr"], Cq, "-cq", Speeds, "p4", BFrameSpec.Standard, EncoderFilter.H264Chroma),
            new("nvenc", "libx265", "hevc_nvenc", EncoderArgumentKind.Nvenc, EncoderPixels.Hardware420,
                ["cq", "vbr", "cbr"], Cq, "-cq", Speeds, "p4", BFrameSpec.Standard, EncoderFilter.HevcChroma),
            new("nvenc", "av1", "av1_nvenc", EncoderArgumentKind.Nvenc, EncoderPixels.Hardware420,
                ["cq", "vbr", "cbr"], new(1, 63, 30, IntegerOnly: true), "-cq", Speeds, "p4",
                new(7, BFrameSpec.ModernError), EncoderFilter.Av1, EncoderProfileFormat.Av1Numeric)
        ];
    }
}
