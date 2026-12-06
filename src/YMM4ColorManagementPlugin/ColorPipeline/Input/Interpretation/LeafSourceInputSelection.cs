namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Interpretation
{
    internal enum LeafSourceInputRoute
    {
        Unresolved,
        StandardSdr,
    }

    internal sealed record LeafSourceInputSelection(LeafSourceInputRoute Route, LeafSourceColorDescriptor Descriptor)
    {
        // YMM4 が選択済みプロバイダーの現在の出力を渡したか、呼び出し側が確認する。
        // この判定はソースの検索、登録、資源へのアクセスを行わない。
        internal static LeafSourceInputSelection Resolve(
            string itemTypeName,
            string? providerTypeName,
            bool hasCurrentStandardOutput)
        {
            if (itemTypeName is not ("TextItem" or "VoiceItem" or "ShapeItem" or "TachieItem"))
            {
                return new(LeafSourceInputRoute.Unresolved,
                    new(LeafSourcePixelEncoding.Unknown, "not-a-generated-leaf", providerTypeName));
            }

            if (StandardSdrDrawingInputInterpretation.Resolve(itemTypeName, providerTypeName, hasCurrentStandardOutput) is { } standard)
            {
                return new(LeafSourceInputRoute.StandardSdr, standard);
            }

            return new(LeafSourceInputRoute.Unresolved,
                new(LeafSourcePixelEncoding.Unknown, "generated-standard-output-unavailable", providerTypeName));
        }

    }
}
