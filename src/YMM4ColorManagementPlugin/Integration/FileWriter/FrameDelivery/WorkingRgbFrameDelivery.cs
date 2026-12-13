// 書き出し先ごとのキャプチャプールから、同じ操作で固定されたタイムライン RGB のフレームを渡す。
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.FileWriter.FrameDelivery
{
    internal sealed class WorkingRgbFrameDelivery(HostComposition host, object gate)
    {
        private readonly Dictionary<HostObjectId, DirectXWriterCapturePool> capturePools = [];
        private DirectXWriterCapturePool CapturePool(HostObjectId writer)
        {
            lock (gate)
            {
                if (!capturePools.TryGetValue(writer, out var pool))
                {
                    capturePools.Add(writer, pool = new());
                }

                return pool;
            }
        }
        internal void ReleaseCapturePool(HostObjectId writer)
        {
            DirectXWriterCapturePool? pool;
            lock (gate)
            {
                capturePools.Remove(writer, out pool);
            }

            pool?.Dispose();
        }
        internal void Deliver(WriterNativeFacade facade, ExportOperationCoordinator.Operation operation,
            WriterSession session, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas, ID2D1Bitmap callback, int index,
            bool borrowNativeGraph, IGraphicsDevicesAndContext graphics, WriterFrameTiming? timing)
        {
            if (!host.Graphics!.TryBorrowIssued(info.Info.Context, out var route, out var routeUse))
            {
                throw new InvalidOperationException("Writer root native context absent.");
            }

            using var borrowed = routeUse;
            if (info.Info.Stage != FrameStage.WorkingRgb || info.ProcessingGeneration <= 0)
            {
                throw new NotSupportedException("Working RGB Writer input is required.");
            }

            CompositeFrameStatus AcquireNative(Action<ICompositeFrameReadScope> draw, out ICompositeFrameSubmission? submission)
                => host.Presenter.TryUseNativeGraph(source, info.Info.Frame, info.Info.Context, draw, out submission);
            DirectXCompositeFrameAcquire? acquire = borrowNativeGraph ? AcquireNative : null;
            using var pixels = DirectXWriterFrameCapture.Capture(host.Presenter, source, info, canvas, route!.Identity, route.Context,
                operation.Cancellation, CapturePool(operation.Writer), acquire, session.ProjectOutputInput, timing, preferQuery: session.NextSequence > 0);
            using var callbackIdentity = route.Identity.Issue(callback, callback);
            var sequence = session.NextSequence;
            session.PublishFrame(callbackIdentity.Resource, new(pixels, index, sequence), source);
            facade.PrepareCallback(callback, callbackIdentity.Resource, sequence, graphics);
        }
    }
}
