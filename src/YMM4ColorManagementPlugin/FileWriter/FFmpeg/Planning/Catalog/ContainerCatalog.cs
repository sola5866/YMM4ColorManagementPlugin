namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    /// <summary>保存設定の識別子、FFmpeg のマルチプレクサー名、出力ファイルの拡張子を対応付けます。</summary>
    internal sealed record ContainerDescriptor(string Token, string Muxer, string Extension);

    internal static class ContainerCatalog
    {
        internal static IReadOnlyList<ContainerDescriptor> Items
        {
            get;
        } =
        [
            new("mp4", "mp4", ".mp4"),
            new("mkv", "matroska", ".mkv"),
        ];
    }
}
