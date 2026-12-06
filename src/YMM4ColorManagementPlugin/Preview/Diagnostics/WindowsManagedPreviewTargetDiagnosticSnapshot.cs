namespace YMM4ColorManagementPlugin.Preview.Diagnostics
{
    // 提示処理が診断値を採取する。診断側はこの値を参照すれば描画先の所有者に依存せずに済む。
    internal sealed record WindowsManagedPreviewTargetDiagnosticSnapshot(
        string GenerationKey,
        string DisplayMode,
        string ActiveRoute,
        string SwapChainFormat,
        bool ColorSpaceTagged,
        bool AcmDeliveryReady,
        bool HdrDeliveryReady,
        double? RawMonitorMaxLuminanceNits,
        double? RawMonitorMaxFullFrameLuminanceNits);
}
