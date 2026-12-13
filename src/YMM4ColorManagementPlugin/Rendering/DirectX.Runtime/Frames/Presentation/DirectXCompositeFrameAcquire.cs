using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    internal delegate CompositeFrameStatus DirectXCompositeFrameAcquire(
        Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? submission);
}
