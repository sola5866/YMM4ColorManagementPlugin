using YMM4ColorManagementPlugin.PluginApi.Preview;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Preview.Planning.ToneMapping;
namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Rendering
{
    // 現在の表示処理がフレームを借りている間だけ使う、ネイティブ内部の変換。
    internal sealed record NativePreviewBaseTransformRequest
    {
        internal required ID2D1Image NativeInput
        {
            get; init;
        }
        internal required bool ApplyProjectAppearance
        {
            get; init;
        }
    }
    internal interface INativePreviewFrameTransform
    {
        PreviewBaseTransformPlan GetBaseTransformPlan(); bool TryTransformBase(NativePreviewBaseTransformRequest request, out object? output);
    }
}
