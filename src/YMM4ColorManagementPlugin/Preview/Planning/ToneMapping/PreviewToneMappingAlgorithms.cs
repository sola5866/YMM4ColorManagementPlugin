// 保存 ID と適用するプレビューのトーンマッピング手法を対応付ける。
namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal enum PreviewToneMappingAlgorithmKind
    {
        EquivalentWhiteRgbScale,
        LuminanceIctcpCompression,
        Bt2020RgbClip,
        HlgReferenceDisplayAdaptation,
    }

    internal static class PreviewToneMappingSettingsNormalizer
    {
        public static PreviewToneMappingAlgorithmKind ParseAlgorithm(string? value) =>
            value?.Trim().ToLowerInvariant() switch
            {
                "luminance-ictcp-compression" => PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression,
                "bt2020-rgb-clip" => PreviewToneMappingAlgorithmKind.Bt2020RgbClip,
                "hlg-reference-display-adaptation" => PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation,
                _ => PreviewToneMappingAlgorithmKind.EquivalentWhiteRgbScale,
            };

        public static string ToStorageId(PreviewToneMappingAlgorithmKind algorithm) => algorithm switch
        {
            PreviewToneMappingAlgorithmKind.LuminanceIctcpCompression => "luminance-ictcp-compression",
            PreviewToneMappingAlgorithmKind.Bt2020RgbClip => "bt2020-rgb-clip",
            PreviewToneMappingAlgorithmKind.HlgReferenceDisplayAdaptation => "hlg-reference-display-adaptation",
            _ => "equivalent-white-rgb-scale",
        };
    }

    internal sealed class PreviewBaseTransformPlan
    {
        public required bool ApplyPixels
        {
            get; init;
        }
        public required bool ContextUnavailable
        {
            get; init;
        }
        public required string Reason
        {
            get; init;
        }
    }
}
