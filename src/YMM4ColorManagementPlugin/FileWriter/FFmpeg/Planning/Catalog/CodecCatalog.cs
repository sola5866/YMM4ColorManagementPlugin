namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    /// <summary>保存するコーデック ID と、通常出力・RGB 出力で起動するソフトウェアエンコーダーを対応付けます。</summary>
    internal sealed record CodecDescriptor(string Token, bool IsHevc, string SoftwareEncoder, string RgbSoftwareEncoder)
    {
        internal string Name => Token switch { "libx264" => "h264", "libx265" => "hevc", _ => Token };
        internal bool IsModern => Token is "av1" or "vp9";
    }

    internal static class CodecCatalog
    {
        internal static IReadOnlyList<CodecDescriptor> Items
        {
            get;
        } =
        [
            new("libx264", false, "libx264", "libx264rgb"),
            new("libx265", true, "libx265", "libx265"),
            new("av1", false, "libsvtav1", ""),
            new("vp9", false, "libvpx-vp9", ""),
        ];
    }
}
