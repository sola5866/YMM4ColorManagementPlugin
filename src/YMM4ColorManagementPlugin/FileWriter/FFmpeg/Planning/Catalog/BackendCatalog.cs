using System.Collections.Immutable;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal sealed record BackendDescriptor(string Token);

    /// <summary>保存キー、画面の選択、FFmpeg の名前から同じエンコーダー仕様を取得します。</summary>
    internal static class BackendCatalog
    {
        internal static readonly ImmutableArray<BackendDescriptor> Items = [new("software"), new("hardware")];
        internal static readonly ImmutableArray<EncoderDescriptor> Encoders =
        [
            .. SoftwareEncoderSpecs.Items, .. NvencEncoderSpecs.Items, .. QsvEncoderSpecs.Items, .. AmfEncoderSpecs.Items
        ];

        internal static EncoderDescriptor Resolve(WriterConfiguration c)
        {
            if (c.EncodingMode == "software")
            {
                return Select("software", c.Codec, c.Av1SoftwareEncoder, c.PixelFormat);
            }

            var encoder = Encoders.FirstOrDefault(e => e.IsHardware && e.Name == c.HardwareEncoder)
                ?? throw new FormatException("Select a hardware encoder.");
            return encoder.Codec == c.Codec ? encoder : throw new FormatException("Hardware encoder and codec do not match.");
        }

        internal static bool SupportsCodec(string backend, string codec) =>
            Encoders.Any(e => e.Backend == backend && e.Codec == codec);

        internal static EncoderDescriptor Select(string backend, string codec, string? av1Encoder = null, string? pixelFormat = null)
        {
            string? variant = backend == "software" && codec == "av1" ? av1Encoder : null;
            var encoder = Encoders.FirstOrDefault(e => e.Backend == backend && e.Codec == codec
                && e.SoftwareVariant == variant && e.Pixels != EncoderPixels.Rgb24)
                ?? throw new FormatException("Unsupported encoding backend or codec.");
            return ForPixelFormat(encoder, pixelFormat);
        }

        // libx264rgb と libx264 は画面の選択と履歴を共有し、画素形式の決定後にだけ区別する。
        internal static EncoderDescriptor ForPixelFormat(EncoderDescriptor encoder, string? pixelFormat) =>
            pixelFormat == "rgb" && !encoder.IsHardware
                ? Encoders.FirstOrDefault(e => e.Codec == encoder.Codec && e.Pixels == EncoderPixels.Rgb24) ?? encoder
                : encoder;

        internal static EncoderDescriptor FromHistory(string? key) =>
            Encoders.FirstOrDefault(e => e.Pixels != EncoderPixels.Rgb24 && e.HistoryKey == key)
                ?? throw new FormatException("Invalid video encoder key.");

        internal static EncoderDescriptor FromCommand(string name) =>
            Encoders.FirstOrDefault(e => e.Name == name || e.CommandAlias == name)
                ?? throw new FormatException("Unsupported video encoder: " + name);
    }
}
