// 設定を複製できるようにし、計画用の識別子を正規化して輝度を有限の有効範囲へ収める。
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal static class WindowsProjectColorSettingsNormalizer
    {
        public static WindowsProjectColorSettings Clone(WindowsProjectColorSettings value) => new()
        {
            DefaultOutputProfile = value.DefaultOutputProfile,
            DefaultSdrWhiteNits = value.DefaultSdrWhiteNits,
            DefaultHdrPeakNits = value.DefaultHdrPeakNits,
        };

        public static WindowsProjectColorSettings Normalize(WindowsProjectColorSettings value)
        {
            value.DefaultOutputProfile = value.DefaultOutputProfile?.Trim().ToLowerInvariant() switch
            {
                "sdr-bt2020" => "sdr-bt2020",
                "srgb" => "srgb",
                "hdr-bt2100-pq" or "pq" => "hdr-bt2100-pq",
                "hdr-bt2100-hlg" or "hlg" => "hdr-bt2100-hlg",
                _ => "sdr-bt709",
            };
            value.DefaultSdrWhiteNits = double.IsFinite(value.DefaultSdrWhiteNits)
                ? Math.Clamp(value.DefaultSdrWhiteNits, 1, 1000)
                : 100;
            value.DefaultHdrPeakNits = double.IsFinite(value.DefaultHdrPeakNits)
                ? Math.Clamp(value.DefaultHdrPeakNits, 1, 10000)
                : 1000;
            return value;
        }
    }
}
