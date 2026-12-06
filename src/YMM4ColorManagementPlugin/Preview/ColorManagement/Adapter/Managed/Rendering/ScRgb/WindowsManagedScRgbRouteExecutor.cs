// 確定した scRGB 表示計画を実行し、検証済みの出力を生成できなければ例外で呼び出し側へ返す。
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Preview.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Preview.Planning.ScRgb;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering.ScRgb
{
    internal static class WindowsManagedScRgbRouteExecutor
    {
        internal static ID2D1Image Transform(
            object resourceOwner,
            ID2D1Image input,
            object graphicsDevices,
            WindowsManagedPreviewTargetDiagnosticSnapshot target,
            WindowsManagedPreviewDeliveryPlan plan,
            PreviewToneMappingState settings,
            TimelineFrameBounds frameBounds, bool requiresFloat32 = false)
        {
            if (WindowsManagedPreviewTransform.TryTransform(
                    resourceOwner,
                    input,
                    graphicsDevices,
                    target,
                    plan,
                    settings,
                    frameBounds,
                    out var output, requiresFloat32))
            {
                return output;
            }
            throw new InvalidOperationException(
                "Windows-managed preview delivery could not produce a validated output.");
        }

        internal static void Dispose(object resourceOwner) =>
            WindowsManagedPreviewTransform.Dispose(resourceOwner);

        internal static SharpGen.Runtime.ComObject[] TakeNativeResources(object resourceOwner) =>
            WindowsManagedPreviewTransform.TakeNativeResources(resourceOwner);

        internal static void DetachInputs(object resourceOwner) =>
            WindowsManagedPreviewTransform.DetachInput(resourceOwner);
    }
}
