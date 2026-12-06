using YMM4ColorManagementPlugin.Integration.Composition.Graphics;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Preview;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;

namespace YMM4ColorManagementPlugin.Integration.Composition.FrameOutput
{
    /// <summary>発行済みのコンテキストに対応する経路を描画層へ渡します。
    /// フレーム、読取り、キャッシュ、予算は各所有者が管理し、予約はパイプラインのファクトリーから受け取ります。</summary>
    internal sealed class NativeCompositeCaptureConnection(NativeGraphicsContextRouter graphics, ICompositeFramePresenter presenter)
    {
        internal CompositeFrameStatus Capture(HostObjectId source, CompositeFrameInfo info, ExecutionContextStamp context,
            IDisposable ownedNativeReservation, out ICompositeFrameCapture? capture)
        {
            var transferred = false;
            capture = null;
            try
            {
                if (!graphics.TryBorrowIssued(context, out var route, out var routeUse))
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                using var borrowed = routeUse;
                DirectXCompositeFrameAcquire? acquire = presenter is CompositeFramePresenter native && native.IsNativePreviewFrame(source, info)
                    ? (Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value) => native.TryUseNativePreview(source, info.Info.Frame, context, callback, out value) : null;
                transferred = true;
                return DirectXCompositeFrameCapture.TrySubmit(presenter, source, info, route!.Identity, route.Context, ownedNativeReservation, out capture, acquire);
            }
            finally
            {
                if (!transferred)
                {
                    ownedNativeReservation.Dispose();
                }
            }
        }
    }
}
