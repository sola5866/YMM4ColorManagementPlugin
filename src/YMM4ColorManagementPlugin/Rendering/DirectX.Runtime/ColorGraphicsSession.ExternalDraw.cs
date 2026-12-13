using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class ColorGraphicsSession
    {
        private LinearGraphResources? linearResources;

        internal ColorResult<IExternalColorDrawScope> OpenExternalDraw(ColorDrawSourceBorrow source)
        {
            ColorDrawBatch? batch = null;
            var transferred = false;
            try
            {
                if (source.Timeline is not { } timeline)
                {
                    return ColorResult<IExternalColorDrawScope>.FromStatus(ColorStatus.Unsupported);
                }

                var opened = TryBeginDrawBatch();
                if (!opened.TryGet(out batch))
                {
                    return ColorResult<IExternalColorDrawScope>.FromStatus(opened.Status);
                }

                batch.TrackSource(source.View);
                var scope = new ExternalDrawScope(this, batch, source, timeline);
                transferred = true;
                return ColorResult<IExternalColorDrawScope>.Ok(scope);
            }
            finally
            {
                if (!transferred)
                {
                    try { batch?.Dispose(); }
                    finally { source.Dispose(); }
                }
            }
        }

        private sealed class ExternalDrawScope(ColorGraphicsSession session, ColorDrawBatch batch,
            ColorDrawSourceBorrow source, ColorTimelineInfo timeline) : IExternalColorDrawScope
        {
            private bool inCallback, pending, finished, hasIntermediate;
            private Result? lastEnd;
            private LinearGraphResources? resources;

            public ColorTimelineInfo Timeline => timeline;

            public ColorStatus UseOutput(ColorOutputAction action)
            {
                ArgumentNullException.ThrowIfNull(action);
                RequireOpen();
                if (inCallback)
                {
                    return ColorStatus.Busy;
                }

                inCallback = true;
                try { return action(source.View); }
                finally { inCallback = false; }
            }

            public ID2D1Image TrackImage(IColorTransformNode transform)
            {
                RequireOpen();
                return batch.TrackImage(source.View, transform);
            }

            public ID2D1Image TrackImage(ID2D1Image image)
            {
                RequireOpen();
                return batch.TrackImage(source.View, image);
            }

            public void TrackRetirement(Action<bool> retire)
            {
                RequireOpen();
                batch.TrackRetirement(retire);
            }

            private LinearGraphResources GetResources()
            {
                RequireOpen();
                if (resources is null)
                {
                    var shared = session.linearResources ??= new();
                    batch.TrackRetirement(shared.Retire);
                    resources = shared;
                }
                return resources;
            }

            public ID2D1Image DecodeLinearBt2020()
                => GetResources().Decode(session.DeviceContext, source.Header, source.View.BorrowedImage);

            public ID2D1Bitmap1 AcquireIntermediateTarget(PixelFormat format)
            {
                if (hasIntermediate)
                {
                    throw new InvalidOperationException("この描画では既に中間面を取得しています。");
                }

                var target = GetResources().AcquireTarget(session.DeviceContext, timeline.Width, timeline.Height, format);
                hasIntermediate = true;
                return target;
            }

            public void BeginSubmission(ID2D1DeviceContext context)
            {
                ArgumentNullException.ThrowIfNull(context);
                RequireOpen();
                if (pending || context.NativePointer != session.DeviceContext.NativePointer)
                {
                    throw new InvalidOperationException("同じ描画コンテキストで、直前の描画を終了してから提出してください。");
                }

                using var target = context.Target ?? throw new InvalidOperationException("描画先が設定されていません。");
                batch.TrackImage(source.View, target);
                pending = true;
            }

            public void ReportEndDraw(Result result)
            {
                RequireOwner();
                if (!pending)
                {
                    throw new InvalidOperationException("EndDraw に対応する提出がありません。");
                }

                lastEnd = result;
                pending = false;
            }

            public ColorStatus Finish()
            {
                RequireOwner();
                if (inCallback)
                {
                    throw new InvalidOperationException("同期借用中の描画は終了できません。");
                }

                finished = true;
                try
                {
                    // 中間描画の成功を、結果のない最終提出の完了証明に使わない。
                    var end = pending ? null : lastEnd;
                    var status = batch.Finish(end, pending || lastEnd.HasValue, out var queue, checkGeneration: true);
                    if (status == ColorStatus.Success && queue is { } completed)
                    {
                        source.RecordDrawCompletion(completed);
                    }

                    return status;
                }
                finally
                {
                    try { batch.Dispose(); }
                    finally { source.Dispose(); }
                }
            }

            public void Dispose()
            {
                if (!finished)
                {
                    _ = Finish();
                }
            }

            private void RequireOwner()
            {
                ObjectDisposedException.ThrowIf(finished, this);
                if (!session.IsDrawingThread)
                {
                    throw new InvalidOperationException("描画を開始したスレッドで操作してください。");
                }
            }

            private void RequireOpen()
            {
                RequireOwner();
                if (lastEnd is { Failure: true } || session.CheckAccess() != ColorStatus.Success)
                {
                    throw new InvalidOperationException("この描画のコンテキストは失効しています。");
                }
            }
        }
    }
}
