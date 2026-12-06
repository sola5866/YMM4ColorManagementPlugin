namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    internal sealed record BackendDescriptor(string Token, IReadOnlyDictionary<string, string> Encoders);

    /// <summary>ハードウェア方式とコーデックの組を FFmpeg のエンコーダー名へ対応付けます。</summary>
    internal static class BackendCatalog
    {
        internal static IReadOnlyList<BackendDescriptor> Items
        {
            get;
        } =
        [
            new("software", new Dictionary<string, string>(StringComparer.Ordinal)),
            new("hardware", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["libx264:nvenc"] = "h264_nvenc", ["libx265:nvenc"] = "hevc_nvenc",
                ["libx264:qsv"] = "h264_qsv", ["libx265:qsv"] = "hevc_qsv",
                ["libx264:amf"] = "h264_amf", ["libx265:amf"] = "hevc_amf",
                ["av1:nvenc"]="av1_nvenc",["av1:qsv"]="av1_qsv",["av1:amf"]="av1_amf",["vp9:qsv"]="vp9_qsv",
            }),
        ];
    }
}
