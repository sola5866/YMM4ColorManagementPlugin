// プロジェクトの見え方を SDR の表示経路に渡すために、原色、相対白への倍率、合成フレームの識別子を保持する。
using YMM4ColorManagementPlugin.Preview.FrameInputs;
namespace YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc
{
    internal sealed record ProjectPreviewAppearancePlan(
        bool ApplyPixels,
        ProjectPreviewPixelGamut OutputGamut,
        float SceneWhiteScale,
        string GenerationKey,
        string Reason,
        double ProjectSdrWhiteNits = 100,
        string Backend = "ApplicationManagedLegacySdr",
        string CompositeFingerprint = "unavailable",
        bool RequiresFloatTimelineMaterialization = false);
}
