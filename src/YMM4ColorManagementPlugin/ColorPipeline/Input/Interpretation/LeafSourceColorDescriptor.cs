namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Interpretation
{
    internal enum LeafSourcePixelEncoding
    {
        Unknown, Srgb
    }
    // 入力画像の符号化とその判定根拠を対にする。観測できた場合はプロバイダー型も記録する。
    internal sealed record LeafSourceColorDescriptor(LeafSourcePixelEncoding Encoding, string Provenance, string? ProviderType = null)
    {
        internal bool IsKnown => Encoding != LeafSourcePixelEncoding.Unknown;
    }
}
