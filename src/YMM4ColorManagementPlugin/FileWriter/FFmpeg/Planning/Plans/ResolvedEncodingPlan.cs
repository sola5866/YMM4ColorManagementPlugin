namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>有効な出力カラースペースをもとに確定した、変更不可のパッキングとエンコードの条件です。</summary>
    internal sealed record ResolvedEncodingPlan(
        WriterConfiguration Configuration, WriterMedia Media, string ColorSpace, string Encoder,
        string Profile, PackedFrameLayout Layout, string InputPixelFormat, string OutputPixelFormat,
        RationalFrameRate InputRate, RationalFrameRate OutputRate)
    {
        internal ResolvedOutputTarget OutputTarget { get; init; } = null!;
        internal bool IsHevc
        {
            get; init;
        }
        internal string DeliveryPrimaries { get; init; } = "";
        internal string DeliveryTransfer { get; init; } = "";
        internal string DeliveryMatrix { get; init; } = "";
        internal bool AllowsStaticHdrMetadata
        {
            get; init;
        }
        internal bool IsHardware => Configuration.EncodingMode == "hardware";
        internal string CodecName => Configuration.Codec switch { "libx264" => "h264", "libx265" => "hevc", _ => Configuration.Codec };
        internal string ColorRange => Layout.Range == "full" ? "pc" : "tv";
        internal string ColorMatrix => Layout.Matrix == "gbr" ? "rgb" : Layout.Matrix;
    }
}
