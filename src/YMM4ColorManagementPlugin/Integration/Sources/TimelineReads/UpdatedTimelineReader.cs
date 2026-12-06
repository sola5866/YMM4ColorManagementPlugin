using YMM4ColorManagementPlugin.PluginApi;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Preview;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal static class UpdatedTimelineReader
    {
        internal static CompositeFrameStatus GetCurrent(HostComposition host, HostObjectId source,
            out CompositeFrameInfo? current, out bool nativeFrame)
        {
            var presenter = host.Presenter;
            var status = presenter.TryGetCurrentFrame(source, out current);
            nativeFrame = status == CompositeFrameStatus.Unavailable && presenter is CompositeFramePresenter native &&
                native.TryGetNativePreviewMetadata(source, out current) == CompositeFrameStatus.Success;
            return nativeFrame ? CompositeFrameStatus.Success : status;
        }

        internal static CompositeFrameStatus TryAcquire(HostComposition host, object native, ID2D1DeviceContext context,
            TimelineRgbSpace space, FrameStamp? expected, out IUpdatedTimelineRgbRead? read)
        {
            read = null;
            var source = host.Identities.Get(native);
            var presenter = host.Presenter;
            var nativePresenter = presenter as CompositeFramePresenter;
            var status = GetCurrent(host, source, out var current, out var nativeFrame);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            if (expected is { } exact && current!.Info.Frame != exact)
            {
                return CompositeFrameStatus.StaleFrame;
            }

            var captured = current!;

            if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(captured.Info.Context, out var route, out var use))
            {
                return CompositeFrameStatus.WrongDevice;
            }

            using (use)
            {
                if (!route!.Identity.IsCurrent(context))
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                DirectXCompositeFrameAcquire acquire = nativeFrame
                    ? (Action<ICompositeFrameReadScope> consume, out ICompositeFrameSubmission? submission)
                        => nativePresenter!.TryUseNativePreview(source, captured.Info.Frame, captured.Info.Context, consume, out submission)
                    : (Action<ICompositeFrameReadScope> consume, out ICompositeFrameSubmission? submission)
                        => presenter.TryUseCurrentFrame(source, captured.Info.Frame, captured.Info.Context, consume, out submission);
                status = DirectXCompositeRgbRead.TryAcquire(captured, context, acquire, space, out var result);
                read = result;
                return status;
            }
        }
    }
}
