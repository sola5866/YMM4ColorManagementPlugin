using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Draw
{
    // 合成条件は確定済みフレームから取得し、トーン設定は現在の表示所有者のスナップショットを使う。
    // フレームを読み出す操作では設定サービスを更新しない。
    internal static class WindowsCompositeFrameContext
    {
        internal static PreviewFrameContext Create(CompositeFrameInfo frame,
            PreviewToneMappingSnapshot tone, PreviewGlobalPolicy policy)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(tone);
            ArgumentNullException.ThrowIfNull(policy);
            if (frame.ProjectHdrPeakNits is not { } peak)
            {
                throw new NotSupportedException("The completed frame does not declare project HDR peak luminance.");
            }

            if (frame.Info.Stage != FrameStage.WorkingRgb ||
                frame.Info.PixelFormat != PixelFormat.Rgba32Float)
            {
                throw new NotSupportedException("The completed frame is not Working RGB.");
            }

            return new PreviewFrameContext
            {
                RequiresFloat32 = true,
                ProjectOutputProfile = frame.ProjectOutputProfile,
                ProjectSdrWhiteNits = frame.ProjectSdrWhiteNits,
                ProjectHdrPeakNits = peak,
                IsWorkingRgb = true,
                MustNotReExpand = frame.MustNotReExpand,
                ContentFingerprint = frame.ContentFingerprint,
                ContentPeakNits = frame.ContentPeakNits ?? 0,
                AppearanceEnabled = policy.AppearanceEnabled,
                MonitorIccEnabled = policy.MonitorIccEnabled,
                DirectWideGamutEnabled = policy.DirectWideGamutEnabled,
                ToneMapping = tone,
                Generation = frame.Info.Frame.UpdateSequence,
            };
        }
    }
}
