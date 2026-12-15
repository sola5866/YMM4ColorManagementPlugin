namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    // 選択されたエンコーダー条件の値です。履歴の管理は設定側が担当する。
    internal static class EncoderControl
    {
        internal static string Backend(WriterConfiguration c) => BackendCatalog.Resolve(c).Backend;
        internal static bool Modern(string codec) => WriterFormatCatalog.Codec(codec).IsModern;
        internal static bool IsAom(WriterConfiguration c) =>
            c.Codec == "av1" && c.EncodingMode == "software" && c.Av1SoftwareEncoder == SoftwareEncoderSpecs.Aom;

        internal static string Mode(WriterConfiguration c) =>
            c.RateControl.Length > 0 ? c.RateControl : BackendCatalog.Resolve(c).DefaultMode;

        internal static bool IsBitrate(WriterConfiguration c) => Mode(c) is "abr" or "vbr" or "cbr";

        internal static string Speed(WriterConfiguration c) =>
            c.Speed.Length == 0 ? BackendCatalog.Resolve(c).DefaultSpeed : c.Speed;

        internal static int ParseBFrames(string text, BFrameSpec spec)
        {
            if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int count)
                || !spec.Accepts(count))
            {
                throw new FormatException(spec.Error);
            }

            return count;
        }

        internal static void Validate(WriterConfiguration c)
        {
            var encoder = BackendCatalog.Resolve(c);
            var mode = Mode(c);
            if (c.Av1SoftwareEncoder is not null and not SoftwareEncoderSpecs.Aom)
            {
                throw new FormatException("Unsupported AV1 software encoder.");
            }

            if (!encoder.Modes.Contains(mode) || !encoder.Speeds.Contains(Speed(c)))
            {
                throw new FormatException("Unsupported rate control or native speed for this encoder.");
            }

            if (IsBitrate(c))
            {
                if (c.VideoBitrate is < 1000 or > 1000000000)
                {
                    throw new FormatException("Video bitrate must be 0.001 to 1000 Mbps.");
                }

                if (mode == "vbr" && (c.MaximumVideoBitrate <= c.VideoBitrate || c.MaximumVideoBitrate > 1000000000))
                {
                    throw new FormatException("VBR maximum bitrate must exceed the target and be at most 1000 Mbps.");
                }

                if (mode is "vbr" or "cbr" && (c.VbvBufferBits ?? c.VideoBitrate * 2) is < 1 or > int.MaxValue)
                {
                    throw new FormatException("VBV buffer must be positive and fit a 32-bit integer.");
                }
            }
            else if (!encoder.Quality.Accepts(c.Crf))
            {
                throw new FormatException("Invalid quality value for this rate control.");
            }

            if (!encoder.BFrames.ValidateOnParse && c.BFrames is < 0 or > BFrameSpec.InputMaximum)
            {
                throw new FormatException(BFrameSpec.RangeError);
            }

            if (!encoder.BFrames.Accepts(c.BFrames))
            {
                throw new FormatException(encoder.BFrames.Error);
            }

            if (c.GopFrames is < 1 or > 1000000 || Modern(c.Codec) && c.GopFrames > 65535)
            {
                throw new FormatException(BFrameSpec.RangeError);
            }
        }
    }
}
