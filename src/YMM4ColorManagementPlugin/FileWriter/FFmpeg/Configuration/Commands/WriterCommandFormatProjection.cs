namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration.Commands
{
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
    }
}
