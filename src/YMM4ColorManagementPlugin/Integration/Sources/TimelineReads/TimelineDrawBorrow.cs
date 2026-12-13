using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal sealed class TimelineDrawBorrow(ColorGraphicsSession session, IDisposable evaluation, IDisposable route,
        FrameSourceRead reader, DirectXTransformOutputLease lease, ID2D1Image image, ColorGraphInfo info,
        bool queueOrdered, bool externalDraw, ColorFrameInfo header, ColorTimelineInfo? timeline, Action<Exception> closeSource) : ColorDrawSourceBorrow
    {
        private bool needsCompletion;
        private bool isolated;
        private bool disposed;
        internal override ColorFrameInfo Header => header;
        internal override ColorTimelineInfo? Timeline => timeline;

        internal override void RecordDrawCompletion(ExecutionContextStamp completedQueue)
        {
            if (externalDraw && !disposed && !isolated)
            {
                reader.Owner.RecordGraphDrawCompletion(reader, completedQueue);
            }
        }

        internal override ColorGraphView View
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed || isolated, this);
                return new(image, info, () => Isolate(new InvalidOperationException("Timeline draw submission is unknown.")),
                    drawSession: session, onSubmitted: MarkCompleted, requiresGpuCompletion: !queueOrdered,
                    onDrawCancelled: externalDraw ? MarkCompleted : null, onImageAccess: MarkRead, timeline: Timeline);
            }
        }

        private void MarkRead()
        {
            ObjectDisposedException.ThrowIf(disposed || isolated, this);
            needsCompletion = true;
        }
        private void MarkCompleted() => needsCompletion = false;

        private void Isolate(Exception failure)
        {
            if (isolated)
            {
                return;
            }

            isolated = true;
            try { lease.RequestHandoff(); }
            finally { closeSource(failure); }
        }

        public override void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            try
            {
                // UseOutput では呼出側が直接描画することもできる。RunDraw で結果を受けた場合は確認済み。
                if (needsCompletion && !isolated)
                {
                    var status = session.CompleteGraphRead();
                    if (status != ColorStatus.Success)
                    {
                        throw new InvalidOperationException($"Timeline graph read could not retire ({status}).");
                    }
                }
            }
            catch (Exception error)
            {
                Isolate(error);
                throw;
            }
            finally
            {
                try
                {
                    try { image.Dispose(); }
                    finally { lease.Dispose(); }
                }
                finally
                {
                    try { reader.Dispose(); }
                    finally
                    {
                        try { route.Dispose(); }
                        finally { evaluation.Dispose(); }
                    }
                }
            }
        }
    }
}
