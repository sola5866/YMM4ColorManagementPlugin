namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Catalog
{
    /// <summary>形式を構成する互いに独立した固定の選択肢を列挙します。</summary>
    internal static class WriterFormatCatalog
    {
        internal static IReadOnlyList<ContainerDescriptor> Containers => ContainerCatalog.Items;
        internal static IReadOnlyList<CodecDescriptor> Codecs => CodecCatalog.Items;
        internal static IReadOnlyList<PixelFormatDescriptor> PixelFormats => PixelFormatCatalog.Items;
        internal static IReadOnlyList<BackendDescriptor> Backends => BackendCatalog.Items;
        internal static IReadOnlyList<DeliveryProfileDescriptor> DeliveryProfiles => DeliveryProfileCatalog.Items;
        internal static IReadOnlySet<int> BitDepths => PixelFormatCatalog.BitDepths;
        internal static IReadOnlySet<string> Ranges => PixelFormatCatalog.Ranges;

        internal static ContainerDescriptor Container(string token) => Containers.FirstOrDefault(x => x.Token == token)
            ?? throw new FormatException("Unsupported container.");
        internal static CodecDescriptor Codec(string token) => Codecs.FirstOrDefault(x => x.Token == token)
            ?? throw new FormatException("Unsupported video codec.");
        internal static PixelFormatDescriptor PixelFormat(string token) => PixelFormats.FirstOrDefault(x => x.Token == token)
            ?? throw new FormatException("Unsupported output format or encoding mode.");
        internal static BackendDescriptor Backend(string token) => Backends.FirstOrDefault(x => x.Token == token)
            ?? throw new FormatException("Unsupported output format or encoding mode.");
        internal static DeliveryProfileDescriptor DeliveryProfile(string token, string message = "Unsupported output color space.") =>
            DeliveryProfiles.FirstOrDefault(x => x.Token == token) ?? throw new FormatException(message);
        internal static IEnumerable<string> HardwareEncoders(string codec) => Backends.Single(x => x.Token == "hardware").Encoders
            .Where(x => x.Key.StartsWith(codec + ":", StringComparison.Ordinal)).Select(x => x.Value);
    }
}
