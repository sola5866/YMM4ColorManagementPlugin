using YMM4ColorManagementPlugin.Integration.Composition.Graphics;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Preview;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition.FrameOutput
{
    /// <summary>現在のルートとプロジェクトの基準白を、値域を制限した標準出力へ渡します。
    /// シェーダーのラッパーはここに置き、描画先と完了確認クエリーの寿命は描画層が管理します。</summary>
    internal sealed class StandardBgra8OutputConnection(NativeGraphicsContextRouter graphics, ICompositeFramePresenter presenter)
    {
        private CompositeFrameStatus GetFrame(HostObjectId source, out CompositeFrameInfo? info)
        {
            if (presenter is CompositeFramePresenter native && native.TryGetNativePreviewMetadata(source, out info) == CompositeFrameStatus.Success)
            {
                return CompositeFrameStatus.Success;
            }

            return presenter.TryGetCurrentFrame(source, out info);
        }
        private DirectXCompositeFrameAcquire? NativeAcquire(HostObjectId source, CompositeFrameInfo info)
            => presenter is CompositeFramePresenter native && native.IsNativePreviewFrame(source, info)
                ? (Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value) => native.TryUseNativePreview(source, info.Info.Frame, info.Info.Context, callback, out value) : null;
        internal CompositeFrameStatus TryDraw(HostObjectId source, TimelineFrameBounds canvas, IGraphicsDevicesAndContext devices,
            Action<ID2D1Image> consumer, out DirectXStandardBgra8Submission? submission, ID2D1Bitmap? writerTarget = null,
            ID2D1Bitmap? snapshotTarget = null)
        {
            submission = null;
            var status = GetFrame(source, out var info);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            if (!graphics.TryBorrowIssued(info!.Info.Context, out var route, out var routeUse))
            {
                return CompositeFrameStatus.WrongDevice;
            }

            using var borrowed = routeUse;
            if (!route!.Identity.IsCurrent(devices.DeviceContext))
            {
                return CompositeFrameStatus.WrongDevice;
            }

            return DirectXStandardBgra8Submission.TrySubmit(presenter, source, info, canvas, route.Identity, route.Context,
                consumer, out submission, nativeAcquire: NativeAcquire(source, info), writerTarget: writerTarget, snapshotTarget: snapshotTarget);
        }
    }
}
