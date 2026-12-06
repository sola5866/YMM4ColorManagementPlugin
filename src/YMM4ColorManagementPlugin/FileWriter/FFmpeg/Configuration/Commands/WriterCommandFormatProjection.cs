namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration.Commands
{
    internal sealed record CommandEncoderSelection(string Codec, string? PixelFormat, string EncodingMode, string HardwareEncoder, string? Av1SoftwareEncoder = null);
    internal sealed record CommandPixelSelection(string PixelFormat, int BitDepth);

    /// <summary>書き出し設定の保存形式と、コマンドのみモードの書式を相互に変換します。</summary>
    internal static class WriterCommandFormatProjection
    {
        internal static string ContainerMuxer(string token) => token switch
        {
            "mp4" => "mp4",
            "mkv" => "matroska",
            _ => throw new FormatException("Unsupported container: " + token),
        };

        internal static string ContainerTokenFromMuxer(string value) =>
            value switch
            {
                "mp4" => "mp4",
                "mkv" or "matroska" => "mkv",
                _ => throw new FormatException("Unsupported container: " + value),
            };

        internal static string EncoderName(WriterConfiguration configuration)
        {
            if (configuration.EncodingMode == "software")
            {
                return EncoderControl.IsAom(configuration) ? "libaom-av1" : configuration.PixelFormat == "rgb" && configuration.Codec == "libx264" ? "libx264rgb" : configuration.Codec switch
                {
                    "av1" => "libsvtav1",
                    "vp9" => "libvpx-vp9",
                    _ => configuration.Codec
                };
            }

            if (configuration.HardwareEncoder is not ("h264_nvenc" or "h264_qsv" or "h264_amf" or "hevc_nvenc" or "hevc_qsv" or "hevc_amf" or "av1_nvenc" or "av1_qsv" or "av1_amf" or "vp9_qsv"))
            {
                throw new FormatException("Select a hardware encoder.");
            }

            string prefix = configuration.Codec switch
            {
                "libx265" => "hevc",
                "libx264" => "h264",
                _ => configuration.Codec
            };
            if (!configuration.HardwareEncoder.StartsWith(prefix + "_", StringComparison.Ordinal))
            {
                throw new FormatException("Hardware encoder and codec do not match.");
            }

            return configuration.HardwareEncoder;
        }

        internal static CommandEncoderSelection CommandEncoder(string value) => value switch
        {
            "h264" or "libx264" => new("libx264", null, "software", ""),
            "libx264rgb" => new("libx264", "rgb", "software", ""),
            "hevc" or "libx265" => new("libx265", null, "software", ""),
            "h264_nvenc" or "h264_qsv" or "h264_amf" => new("libx264", null, "hardware", value),
            "hevc_nvenc" or "hevc_qsv" or "hevc_amf" => new("libx265", null, "hardware", value),
            "libsvtav1" => new("av1", null, "software", ""),
            "libaom-av1" => new("av1", null, "software", "", "libaom-av1"),
            "libvpx-vp9" => new("vp9", null, "software", ""),
            "av1_nvenc" or "av1_qsv" or "av1_amf" => new("av1", null, "hardware", value),
            "vp9_qsv" => new("vp9", null, "hardware", value),
            _ => throw new FormatException("Unsupported video encoder: " + value),
        };

        internal static CommandPixelSelection CommandPixel(string value) => value.TrimStart('+') switch
        {
            "yuv420p" or "nv12" => new("yuv420", 8),
            "yuv420p10le" or "p010le" => new("yuv420", 10),
            "yuv422p" => new("yuv422", 8),
            "yuv422p10le" => new("yuv422", 10),
            "yuv444p" => new("yuv444", 8),
            "yuv444p10le" => new("yuv444", 10),
            "gbrp" or "rgb24" => new("rgb", 8),
            "gbrp10le" => new("rgb", 10),
            _ => throw new FormatException("Unsupported pixel format: " + value),
        };

        internal static string CommandPixel(WriterConfiguration configuration)
        {
            if (configuration.EncodingMode == "hardware")
            {
                return configuration.BitDepth == 10 ? "p010le" : "nv12";
            }

            if (configuration.PixelFormat == "rgb")
            {
                return configuration.Codec == "libx264" ? "rgb24" : configuration.BitDepth == 10 ? "gbrp10le" : "gbrp";
            }

            return configuration.PixelFormat + "p" + (configuration.BitDepth == 10 ? "10le" : "");
        }
    }
}
