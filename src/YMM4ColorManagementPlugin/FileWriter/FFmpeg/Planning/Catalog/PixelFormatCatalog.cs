namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    /// <summary>画素形式ごとの色差の間引き、サンプル位置、サンプリング方法を定義します。</summary>
    internal sealed record PixelFormatDescriptor(string Token, int HorizontalSubsampling, int VerticalSubsampling, string ChromaLocation, string SamplingPolicy);

    internal static class PixelFormatCatalog
    {
        internal static IReadOnlyList<PixelFormatDescriptor> Items
        {
            get;
        } =
        [
            new("rgb", 1, 1, "unspecified", "none"),
            new("yuv420", 2, 2, "left", "420-left-vertical-box"),
            new("yuv422", 2, 1, "left", "cosited-left-point"),
            new("yuv444", 1, 1, "unspecified", "none"),
        ];

        internal static IReadOnlySet<int> BitDepths { get; } = new HashSet<int> { 8, 10 };
        internal static IReadOnlySet<string> Ranges { get; } = new HashSet<string>(["limited", "full"], StringComparer.Ordinal);
    }
}
