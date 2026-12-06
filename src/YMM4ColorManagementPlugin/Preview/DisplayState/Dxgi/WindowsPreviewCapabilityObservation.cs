// DXGI の照会結果を対象の表示世代に結び付け、取得できなかった場合も理由を残す。
namespace YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi
{
    internal sealed record WindowsDisplayCapabilityObservation(
        WindowsDisplayOutputDescription? Values, string Reason, string TargetGeneration)
    {
        public string Source => "IDXGIOutput6.GetDesc1";
        public string DefaultValuePossibility => "unknown";
        public string GenerationKey => TargetGeneration + "|" + Reason + "|" + Values?.GenerationKey;
        public static WindowsDisplayCapabilityObservation Unavailable(string reason, string targetGeneration) => new(null, reason, targetGeneration);
    }
}
