namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Interpretation
{
    internal static class StandardSdrDrawingInputInterpretation
    {
        public static LeafSourceColorDescriptor? Resolve(string itemTypeName, string? providerTypeName, bool hasCurrentStandardOutput)
        {
            // 今回の標準出力を確認できた YMM4 の既知アイテムに限り、sRGB と解釈する。
            if (!hasCurrentStandardOutput)
            {
                return null;
            }

            return itemTypeName switch
            {
                "TextItem" or "VoiceItem" => new(LeafSourcePixelEncoding.Srgb, "ymm4-generated-text"),
                "ShapeItem" => new(LeafSourcePixelEncoding.Srgb, "ymm4-standard-shape-output", providerTypeName),
                "TachieItem" => new(LeafSourcePixelEncoding.Srgb, "ymm4-standard-tachie-output", providerTypeName),
                _ => null,
            };
        }
    }
}
