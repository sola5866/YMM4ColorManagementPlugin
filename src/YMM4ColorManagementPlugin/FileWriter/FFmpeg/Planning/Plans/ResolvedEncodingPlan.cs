namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>有効な出力色と設定から確定した、パッキング・エンコード・ファイル確定の条件です。</summary>
    internal sealed record ResolvedEncodingPlan(
        WriterConfiguration Configuration, WriterMedia Media, DeliveryProfileDescriptor Delivery, string ColorRange,
        EncoderDescriptor Descriptor, CodecDescriptor Codec, string Profile, string FfmpegProfile,
        PackedFrameLayout Layout, string InputPixelFormat, string OutputPixelFormat,
        RationalFrameRate InputRate, RationalFrameRate OutputRate,
        ResolvedOutputTarget OutputTarget, OutputFinalizationPlan Finalization)
    {
        internal string Encoder => Descriptor.Name;
        internal bool IsHardware => Descriptor.IsHardware;
        internal bool IsHevc => Codec.IsHevc;
        internal string CodecName => Codec.Name;
        internal string ColorSpace => Delivery.Token;
        internal string DeliveryPrimaries => Delivery.Primaries;
        internal string DeliveryTransfer => Delivery.Transfer;
        internal string DeliveryMatrix => Delivery.Matrix;
        internal bool AllowsStaticHdrMetadata => Delivery.AllowsStaticHdrMetadata;
        internal string ColorMatrix => Layout.Matrix == "gbr" ? "rgb" : Layout.Matrix;
    }
}
