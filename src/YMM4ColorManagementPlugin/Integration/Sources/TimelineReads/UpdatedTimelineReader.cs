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
                native.TryGetNativeGraphMetadata(source, out current) == CompositeFrameStatus.Success;
            return nativeFrame ? CompositeFrameStatus.Success : status;
        }

        internal static CompositeFrameStatus TryAcquire(HostComposition host, object native, ID2D1DeviceContext context,
            TimelineRgbSpace space, FrameStamp? expected, out IUpdatedTimelineRgbRead? read)
        {
            read = null;
            var evaluation = TimelineEvaluationGate.For(native).TryEnterRead();
            if (evaluation is null)
            {
                return CompositeFrameStatus.Busy;
            }

            IDisposable? routeUse = null;
            try
            {
                var source = host.Identities.Get(native);
                var presenter = host.Presenter;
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

                if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(captured.Info.Context, out var route, out routeUse))
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                if (!route!.Identity.IsCurrent(context))
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                status = TryAcquirePublished(presenter, captured, nativeFrame, context, space, out var result);
                if (result is not null)
                {
                    result.KeepSourceEvaluation(evaluation, routeUse!);
                    evaluation = routeUse = null;
                }
                read = result;
                return status;
            }
            finally
            {
                try { routeUse?.Dispose(); }
                finally { evaluation?.Dispose(); }
            }
        }

        internal static CompositeFrameStatus TryAcquirePublished(ICompositeFramePresenter presenter, CompositeFrameInfo frame,
            bool nativeFrame, ID2D1DeviceContext context, TimelineRgbSpace space, out DirectXCompositeRgbRead? read)
        {
            var header = frame.Info;
            DirectXCompositeFrameAcquire acquire = nativeFrame
                ? (Action<ICompositeFrameReadScope> consume, out ICompositeFrameSubmission? submission)
                    => ((CompositeFramePresenter)presenter).TryUseNativeGraph(header.Frame.Source, header.Frame, header.Context, consume, out submission)
                : (Action<ICompositeFrameReadScope> consume, out ICompositeFrameSubmission? submission)
                    => presenter.TryUseCurrentFrame(header.Frame.Source, header.Frame, header.Context, consume, out submission);
            return DirectXCompositeRgbRead.TryAcquire(frame, context, acquire, space, out read);
        }
    }
}
