using System.Collections.Immutable;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal static class AmfEncoderSpecs
    {
        internal const string H264BFrameError = "H.264 AMF requires 0 to 3 B-frames. Omit -bf for automatic selection.";
        internal const string HevcBFrameError = "HEVC AMF B-frame control has not been verified.";
        private static readonly ImmutableArray<string> Speeds = ["speed", "balanced", "quality"];
        internal static readonly EncoderDescriptor H264 =
            new("amf", "libx264", "h264_amf", EncoderArgumentKind.Amf, EncoderPixels.Hardware420EightBit,
                ["cqp", "vbr", "cbr"], new(0, 51, 18, IntegerOnly: true), "--cm-qp", Speeds, "balanced",
                new(3, H264BFrameError, LegacyMaximum: BFrameSpec.InputMaximum, ValidateOnParse: true), EncoderFilter.H264Chroma);

        internal static readonly ImmutableArray<EncoderDescriptor> Items =
        [
            H264,
            new("amf", "libx265", "hevc_amf", EncoderArgumentKind.Amf, EncoderPixels.Hardware420,
                ["cqp", "vbr", "cbr"], new(0, 51, 18, IntegerOnly: true), "--cm-qp", Speeds, "balanced",
                new(null, HevcBFrameError), EncoderFilter.HevcChromaOnCopy),
            new("amf", "av1", "av1_amf", EncoderArgumentKind.Amf, EncoderPixels.Hardware420,
                ["vbr", "cbr", "cqp"], new(1, 255, 80, IntegerOnly: true), "--cm-qp", Speeds, "balanced",
                BFrameSpec.Automatic, EncoderFilter.Av1)
        ];
    }
}
