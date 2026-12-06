namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    // 色と表示方針は借用する合成フレームの同じ更新から取り出す。
    internal sealed record ManagedPreviewFrameFacts(
        string ProjectOutputProfile, double ProjectSdrWhiteNits, double ProjectHdrPeakNits,
        bool IsWorkingRgb, bool MustNotReExpand, string ContentFingerprint, double ContentPeakNits,
        bool AppearanceEnabled, bool MonitorIccEnabled, bool DirectWideGamutEnabled, int Width, int Height, ManagedPreviewFrameUpdate Update);
}
