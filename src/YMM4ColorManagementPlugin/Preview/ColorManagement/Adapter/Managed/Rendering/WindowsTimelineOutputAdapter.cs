// 借用中のフレーム変換に基本の表示変換を要求し、Direct2D 画像が返る場合だけ描画側に渡す。
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering
{
    internal static class WindowsTimelineOutputAdapter
    {
        internal static ID2D1Image Transform(
            INativePreviewFrameTransform frameTransform,
            ID2D1Image value,
            bool applyProjectAppearance)
        {
            if (!frameTransform.TryTransformBase(new NativePreviewBaseTransformRequest
            {
                NativeInput = value,
                ApplyProjectAppearance = applyProjectAppearance,
            }, out var output)
                || output is not ID2D1Image image)
            {
                throw new InvalidOperationException(
                    "The Core Preview API could not produce the base display transform.");
            }
            return image;
        }

    }
}
