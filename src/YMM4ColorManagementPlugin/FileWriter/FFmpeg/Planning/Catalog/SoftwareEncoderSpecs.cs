using System.Collections.Immutable;
using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal static class SoftwareEncoderSpecs
    {
        private static readonly ImmutableArray<string> Presets =
            ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];

        internal const string Aom = "libaom-av1";
        internal static readonly ImmutableArray<EncoderDescriptor> Items =
        [
            AvcOrHevc("libx264", "libx264", EncoderPixels.Yuv, "h264"),
            AvcOrHevc("libx264", "libx264rgb", EncoderPixels.Rgb24, null),
            AvcOrHevc("libx265", "libx265", EncoderPixels.YuvAndRgb, "hevc"),
            Modern("av1", "libsvtav1", EncoderPixels.Yuv420, 10, "6", EncoderFilter.Av1),
            Modern("av1", Aom, EncoderPixels.Yuv, 8, "4", EncoderFilter.Av1, Aom),
            Modern("vp9", "libvpx-vp9", EncoderPixels.Yuv, 4, "2", EncoderFilter.Vp9)
        ];

        private static EncoderDescriptor AvcOrHevc(string codec, string name, EncoderPixels pixels, string? alias) =>
            new("software", codec, name, EncoderArgumentKind.Software, pixels,
                ["crf", "abr"], new(0, 51, 18, IntegerOnly: false), "-crf", Presets, "medium",
                BFrameSpec.Standard, EncoderFilter.None, CommandAlias: alias);

        private static EncoderDescriptor Modern(string codec, string name, EncoderPixels pixels, int maxSpeed,
            string defaultSpeed, EncoderFilter filter, string? variant = null) =>
            new("software", codec, name, EncoderArgumentKind.Software, pixels,
                ["crf", "abr"], new(0, 63, 30, IntegerOnly: true), "-crf",
                [.. Enumerable.Range(0, maxSpeed + 1).Select(n => n.ToString(CultureInfo.InvariantCulture))],
                defaultSpeed, BFrameSpec.Automatic, filter, SoftwareVariant: variant);
    }
}
