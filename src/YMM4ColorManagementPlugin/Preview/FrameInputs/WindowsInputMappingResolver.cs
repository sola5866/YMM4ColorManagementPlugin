// プロジェクトのプロファイル文字列を既知の ID に変換し、未設定や未知の値には SDR BT.709 を使用する。

namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal static class WindowsInputMappingResolver
    {
        public static ColorProfileId ParseProfile(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "sdr-bt2020" => ColorProfileId.SdrBt2020,
            "srgb" => ColorProfileId.Srgb,
            "hdr-bt2100-pq" or "pq" => ColorProfileId.HdrBt2100Pq,
            "hdr-bt2100-hlg" or "hlg" => ColorProfileId.HdrBt2100Hlg,
            _ => ColorProfileId.SdrBt709,
        };
    }
}
