using Newtonsoft.Json;
#if !UNIFIED_PREVIEW
using YMM4ColorManagementPlugin.PluginApi.Preview;
#endif

using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.Settings
{
    // 標準設定ページは設定値を保存し、実行時の改訂番号は共有サービスが管理する。
    [JsonObject(MemberSerialization.OptIn)]
    internal sealed record PreviewToneMappingPreferences
    {
        public PreviewToneMappingPreferences()
        {
        }
        internal PreviewToneMappingPreferences(string method, double peak)
        {
            Method = method;
            DisplayPeakLuminanceNits = peak;
        }
        [JsonProperty] public string Method { get; init; } = "off";
        [JsonProperty] public double DisplayPeakLuminanceNits { get; init; } = 100;
    }

    internal sealed record PreviewToneMappingState(string Method, double DisplayPeakLuminanceNits, long Generation = 0)
    {
        internal static PreviewToneMappingState Default => new("off", 100);
        internal bool IsActive => Method != "off";
        private static bool IsKnownMethod(string? method) => method is "off" or "equivalent-white-rgb-scale" or "luminance-ictcp-compression"
            or "bt2020-rgb-clip" or "hlg-reference-display-adaptation";
        internal bool IsSupported => IsKnownMethod(Method);
        internal PreviewToneMappingAlgorithmKind Algorithm => PreviewToneMappingSettingsNormalizer.ParseAlgorithm(Method);
        // 手法を切り替えた場合も、ピーク輝度は選択中の手法に対応する nit 範囲で正規化する。
        internal static PreviewToneMappingState Normalize(PreviewToneMappingState value)
        {
            var token = value.Method?.Trim().ToLowerInvariant();
            var method = IsKnownMethod(token) ? token! : value.Method ?? "off";
            var hlg = method == "hlg-reference-display-adaptation";
            return value with
            {
                Method = method,
                DisplayPeakLuminanceNits = double.IsFinite(value.DisplayPeakLuminanceNits)
                ? Math.Clamp(value.DisplayPeakLuminanceNits, hlg ? 400 : 100, hlg ? 2000 : 10000) : hlg ? 400 : 100
            };
        }
        internal static bool TryValidate(PreviewToneMappingPreferences? value, out PreviewToneMappingPreferences normalized)
        {
            var method = value?.Method?.Trim().ToLowerInvariant();
            var peak = value?.DisplayPeakLuminanceNits ?? double.NaN;
            var hlg = method == "hlg-reference-display-adaptation";
            if (!IsKnownMethod(method) || !double.IsFinite(peak) || peak < (hlg ? 400 : 100) || peak > (hlg ? 2000 : 10000))
            {
                normalized = new();
                return false;
            }
            normalized = new(method!, peak);
            return true;
        }
#if !UNIFIED_PREVIEW
        internal static PreviewToneMappingState FromSnapshot(PreviewToneMappingSnapshot value) =>
            new(value.Settings.Method, value.Settings.DisplayPeakLuminanceNits, value.Generation);
#endif
    }
}
