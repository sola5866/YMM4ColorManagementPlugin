namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    /// <summary>配信用の色プロファイル ID に対し、実際の画素の符号化とコンテナーに記録するタグを対応付けます。</summary>
    internal sealed record DeliveryProfileDescriptor(string Token, string GamutId, string TransferId,
        string Primaries, string Transfer, string Matrix, string DefaultCodec, int DefaultBitDepth, bool AllowsStaticHdrMetadata)
    {
        internal string EncodingId => GamutId + "-" + TransferId;
        internal string DestinationGamutId => GamutId;
    }

    internal static class DeliveryProfileCatalog
    {
        internal static IReadOnlyList<DeliveryProfileDescriptor> Items
        {
            get;
        } =
        [
            new("sdr-bt709", "bt709-d65", "gamma-2.4", "bt709", "bt709", "bt709", "libx264", 8, false),
            new("sdr-bt2020", "bt2020-d65", "gamma-2.4", "bt2020", "bt2020-10", "bt2020nc", "libx264", 8, false),
            new("srgb", "bt709-d65", "srgb", "bt709", "iec61966-2-1", "bt709", "libx264", 8, false),
            new("hdr-bt2100-pq", "bt2020-d65", "pq", "bt2020", "smpte2084", "bt2020nc", "libx265", 10, true),
            new("hdr-bt2100-hlg", "bt2020-d65", "hlg", "bt2020", "arib-std-b67", "bt2020nc", "libx265", 10, false),
        ];

        internal static DeliveryProfileDescriptor? Find(string gamutId, string transferId)
            => Items.SingleOrDefault(item => item.GamutId == gamutId && item.TransferId == transferId);
    }
}
