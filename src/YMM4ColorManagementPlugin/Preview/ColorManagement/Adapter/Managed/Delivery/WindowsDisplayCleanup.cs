// 表示資源を片付ける処理を順に試み、失敗した処理を診断へ記録して後続の後片付けを続ける。
using YMM4ColorManagementPlugin.Preview.Diagnostics;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery
{
    internal static class WindowsDisplayCleanup
    {
        internal static void RunBestEffort(string scope, params Action[] cleanupSteps)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(scope);
            ArgumentNullException.ThrowIfNull(cleanupSteps);
            foreach (var cleanup in cleanupSteps)
            {
                if (cleanup is null)
                {
                    continue;
                }

                try
                {
                    cleanup();
                }
                catch (Exception ex)
                {
                    WindowsProbeLog.Info(
                        $"HDR Harmony Probe: Windows display {scope} cleanup failed: "
                        + ex.GetType().Name
                        + ": "
                        + ex.Message);
                }
            }
        }
    }
}
