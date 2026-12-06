using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;
namespace YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc
{
    // モニター ICC の実行段階に、不変の入力条件を渡す。
    // 世代単位の失敗記録と描画資源は実行側で管理する。
    internal sealed record MonitorIccSdrFramePlan(
        bool IdentityEnabled,
        bool MonitorIccEnabled,
        bool DirectEnabled,
        MonitorColorProfileDescriptor? MonitorProfile,
        string DirectGeneration,
        MonitorIccSdrDirectPreviewPlan Direct,
        ProjectPreviewAppearancePlan? Appearance,
        MonitorIccSdrMonitorSourceProfile DirectSourceProfile,
        string ProjectOutputProfile,
        double ProjectHdrPeakNits,
        bool CanonicalInput,
        double ContentPeakNits,
        bool MustNotReExpand);
}
