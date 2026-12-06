namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    // 選択されたエンコーダー条件の値です。履歴の管理は設定側が担当する。
    internal static class EncoderControl
    {
        internal static string Backend(WriterConfiguration c) => c.EncodingMode == "software" ? "software"
            : c.HardwareEncoder.EndsWith("_qsv", StringComparison.Ordinal) ? "qsv"
            : c.HardwareEncoder.EndsWith("_nvenc", StringComparison.Ordinal) ? "nvenc"
            : c.HardwareEncoder.EndsWith("_amf", StringComparison.Ordinal) ? "amf"
            : throw new FormatException("Select a supported hardware encoder.");
        internal static bool Modern(string codec) => codec is "av1" or "vp9";
        internal static bool IsAom(WriterConfiguration c) => c.Codec == "av1" && c.EncodingMode == "software" && c.Av1SoftwareEncoder == "libaom-av1";
        internal static string DefaultMode(string backend, string codec = "libx264") => Modern(codec) && backend is "qsv" or "amf" ? "vbr" : backend switch { "software" => "crf", "qsv" => "icq", "nvenc" => "cq", "amf" => "cqp", _ => throw new FormatException("Unsupported encoding backend.") };
        internal static string[] Modes(string backend, string codec = "libx264") => backend == "software" ? ["crf", "abr"] : Modern(codec) && backend == "qsv" ? ["vbr", "cbr"] : Modern(codec) && backend == "amf" ? ["vbr", "cbr", "cqp"] : [DefaultMode(backend, codec), "vbr", "cbr"];
        internal static string Mode(WriterConfiguration c) => c.RateControl.Length > 0 ? c.RateControl
            : DefaultMode(Backend(c), c.Codec);
        internal static bool IsBitrate(WriterConfiguration c) => Mode(c) is "abr" or "vbr" or "cbr";
        internal static string[] Speeds(string backend, string codec = "libx264", string? av1Encoder = null) => backend == "software" && Modern(codec) ? Enumerable.Range(0, codec == "av1" ? av1Encoder == "libaom-av1" ? 9 : 11 : 5).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray() : backend switch
        {
            "software" => ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"],
            "qsv" => ["veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"],
            "nvenc" => ["p1", "p2", "p3", "p4", "p5", "p6", "p7"],
            "amf" => ["speed", "balanced", "quality"],
            _ => throw new FormatException("Unsupported encoding backend."),
        };
        internal static string DefaultSpeed(string backend, string codec = "libx264", string? av1Encoder = null) => backend == "software" && Modern(codec) ? codec == "av1" ? av1Encoder == "libaom-av1" ? "4" : "6" : "2" : backend switch { "nvenc" => "p4", "amf" => "balanced", _ => "medium" };
        internal static double DefaultQuality(string backend, string codec) => Modern(codec) ? backend == "amf" ? 80 : 30 : 18;
        internal static string Speed(WriterConfiguration c) => c.Speed.Length == 0 ? DefaultSpeed(Backend(c), c.Codec, c.Av1SoftwareEncoder) : c.Speed;
        internal static void Validate(WriterConfiguration c)
        {
            var backend = Backend(c);
            var mode = Mode(c);
            if (c.Av1SoftwareEncoder is not null and not "libaom-av1")
            {
                throw new FormatException("Unsupported AV1 software encoder.");
            }

            if (!Modes(backend, c.Codec).Contains(mode) || !Speeds(backend, c.Codec, c.Av1SoftwareEncoder).Contains(Speed(c)))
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
            else if (!double.IsFinite(c.Crf) || c.Crf < 0 || c.Crf > (Modern(c.Codec) ? backend == "amf" ? 255 : 63 : 51) || mode == "cq" && c.Crf <= 0
                || Modern(c.Codec) && (c.Crf != Math.Truncate(c.Crf) || backend == "amf" && c.Crf < 1)
                || mode == "icq" && c.Crf < 1 || mode is "icq" or "cqp" && c.Crf != Math.Truncate(c.Crf))
            {
                throw new FormatException("Invalid quality value for this rate control.");
            }

            if (c.GopFrames is < 1 or > 1000000 || Modern(c.Codec) && c.GopFrames > 65535 || c.BFrames is < 0 or > 16)
            {
                throw new FormatException("GOP/B-frame value is outside its supported range.");
            }

            if (Modern(c.Codec) && c.BFrames is not null && (c.Codec != "av1" || backend != "nvenc" || c.BFrames > 7))
            {
                throw new FormatException("Manual B control is available only for NVENC AV1 (0–7). SVT, VP9 and other AV1 backends use automatic reference structure.");
            }

            if (c.BFrames is not null && backend == "amf" && c.Codec == "libx265")
            {
                throw new FormatException("HEVC AMF B-frame control has not been verified.");
            }
        }
    }
}
