namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    /// <summary>保存するコーデック ID と映像形式名を対応付けます。</summary>
    internal sealed record CodecDescriptor(string Token, bool IsHevc)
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
            new("libx264", false),
            new("libx265", true),
            new("av1", false),
            new("vp9", false),
        ];
    }
}
