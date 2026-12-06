namespace YMM4ColorManagementPlugin.ColorPipeline.Transforms.Planning
{
    // 準備済み変換で使うプロバイダーと、保存用の厳密変換識別子を管理する。
    internal static class ColorTransformBackendResolver
    {
        internal const string AnalyticProviderId = "analytic";
        internal const string OpenColorIOProviderId = "opencolorio";
        internal const string CanonicalContractVersion = "canonical-linear-bt2020-v1";
        internal const string CanonicalToSrgbTransformId = "bt2020-linear-to-bt709-srgb-v1";
        internal const string SrgbToCanonicalTransformId = "bt709-srgb-to-bt2020-linear-v1";
    }
}
