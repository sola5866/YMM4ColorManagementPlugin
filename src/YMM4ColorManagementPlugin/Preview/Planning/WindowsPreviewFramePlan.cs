using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Planning.ScRgb;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;

namespace YMM4ColorManagementPlugin.Preview.Planning
{
    // 提示側がフレームの不変計画を保持し、描画側には工程別の計画を渡す。
    // 計画が保持するのは設定と変換条件で、ホストや GPU 資源の寿命は実行側で管理する。
    internal sealed record WindowsDisplayFramePlan(
        PreviewToneMappingState Settings,
        double ProjectSdrWhiteNits,
        PreviewToneMappingPlan CommonTone,
        WindowsManagedPreviewDeliveryPlan? ManagedDelivery,
        MonitorIccSdrFramePlan? MonitorIccDelivery = null);
}
