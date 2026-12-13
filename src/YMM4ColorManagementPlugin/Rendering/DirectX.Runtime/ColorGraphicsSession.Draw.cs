using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class ColorGraphicsSession
    {
        private DrawQueueCompletion? drawQueueCompletion;
        internal bool? UsesDrawEventQueryForTests => drawQueueCompletion?.UsesEventQuery;

        public ColorStatus RunDraw(ColorDrawTarget target, ColorDrawAction action)
        {
            ArgumentNullException.ThrowIfNull(action);
            return RunDrawCore(target, default, action, null);
        }

        public ColorStatus RunDraw(ColorDrawTarget target, scoped ColorGraphView frame, ColorGraphDrawAction action)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (frame.BorrowedImage is not { NativePointer: not 0 })
            {
                return ColorStatus.NoOutput;
            }
            if (frame.DrawSession is { } producer && !ReferenceEquals(producer, this))
            {
                return ColorStatus.WrongDevice;
            }

            return RunDrawCore(target, frame, null, action);
        }

        private ColorStatus RunDrawCore(ColorDrawTarget target, scoped ColorGraphView frame,
            ColorDrawAction? action, ColorGraphDrawAction? drawGraph)
        {
            ArgumentNullException.ThrowIfNull(target.Bitmap);
            ObjectDisposedException.ThrowIf(target.Bitmap.NativePointer == 0, target.Bitmap);
            if (target.Dpi is { } requested && (!float.IsFinite(requested.X) || requested.X <= 0 ||
                !float.IsFinite(requested.Y) || requested.Y <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(target));
            }

            var opened = TryBeginDrawBatch();
            if (!opened.TryGet(out var batch))
            {
                return opened.Status;
            }

            using (batch)
            {
                var result = ColorStatus.Failed;
                var context = DeviceContext;
                using var previousTarget = context.Target;
                context.GetDpi(out float dpiX, out float dpiY);
                var previousTransform = context.Transform;
                var previousUnits = context.UnitMode;
                var previousBlend = context.PrimitiveBlend;
                var previousControls = context.RenderingControls;
                var previousAntialias = context.AntialiasMode;
                var previousTextAntialias = context.TextAntialiasMode;
                bool began = false;
                try
                {
                    try
                    {
                        batch.TrackTarget(target.Bitmap);
                        target.Bitmap.GetDpi(out float targetDpiX, out float targetDpiY);
                        context.Target = target.Bitmap;
                        context.SetDpi(target.Dpi?.X ?? targetDpiX, target.Dpi?.Y ?? targetDpiY);
                        context.UnitMode = UnitMode.Dips;
                        context.BeginDraw();
                        began = true;
                    }
                    catch (SharpGenException error)
                    {
                        return FromNativeError(error.HResult);
                    }

                    var draw = new ColorDrawContext(batch);
                    if (drawGraph is null)
                    {
                        action!(draw);
                    }
                    else
                    {
                        batch.TrackSource(frame);
                        drawGraph(draw, frame);
                    }
                }
                finally
                {
                    var end = began ? EndTargetDraw(context) : null;
                    try
                    {
                        context.Target = previousTarget;
                        context.SetDpi(dpiX, dpiY);
                        context.Transform = previousTransform;
                        context.UnitMode = previousUnits;
                        context.PrimitiveBlend = previousBlend;
                        context.RenderingControls = previousControls;
                        context.AntialiasMode = previousAntialias;
                        context.TextAntialiasMode = previousTextAntialias;
                    }
                    finally
                    {
                        if (began)
                        {
                            result = batch.Finish(end, mayHaveSubmitted: true);
                        }
                    }
                }

                return result;
            }
        }

        private static Result? EndTargetDraw(ID2D1DeviceContext context)
        {
            try
            {
                return context.EndDraw();
            }
            catch (SharpGenException error)
            {
                return new Result(error.HResult);
            }
            catch (Exception error)
            {
                Trace.TraceError("Color draw EndDraw returned no result. {0}", error);
                return null;
            }
        }

        internal ColorResult<ColorDrawBatch> TryBeginDrawBatch()
        {
            var access = CheckAccess();
            if (access != ColorStatus.Success)
            {
                return ColorResult<ColorDrawBatch>.FromStatus(access);
            }

            lock (drawGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (drawFailure is { } failure)
                {
                    return ColorResult<ColorDrawBatch>.FromStatus(failure);
                }

                if (drawOpen)
                {
                    return ColorResult<ColorDrawBatch>.FromStatus(ColorStatus.Busy);
                }

                var batch = new ColorDrawBatch(this);
                drawOpen = true;
                return ColorResult<ColorDrawBatch>.Ok(batch);
            }
        }

        internal ColorStatus CompleteGraphRead() => CompleteGraphRead(out _);

        internal ColorStatus CompleteGraphRead(out ExecutionContextStamp? completedQueue)
        {
            completedQueue = null;
            if (!IsDrawingThread)
            {
                return ColorStatus.WrongThread;
            }

            lock (drawGate)
            {
                if (disposed != 0 && !drawOpen)
                {
                    return ColorStatus.Stopped;
                }

                try
                {
                    drawIdentity ??= new(context);
                    drawQueueCompletion ??= new(drawIdentity, context);
                    return drawQueueCompletion.WaitForSubmittedDraw(out completedQueue);
                }
                catch (Exception error)
                {
                    Trace.TraceError("Color draw queue completion failed. {0}", error);
                    return error is SharpGenException native ? FromNativeError(native.HResult) : ColorStatus.Failed;
                }
            }
        }

        internal void EndDrawBatch(ColorStatus? status)
        {
            lock (drawGate)
            {
                if (status is not (null or ColorStatus.Success))
                {
                    drawFailure ??= status;
                }

                drawOpen = false;
                RetireDisposedDrawResources();
            }
        }

        private void RetireDisposedDrawResources()
        {
            if (disposed == 0 || drawOpen)
            {
                return;
            }

            try
            {
                try { linearResources?.Dispose(); }
                finally { drawQueueCompletion?.Dispose(); }
            }
            finally
            {
                linearResources = null;
                drawQueueCompletion = null;
                if (drawIdentity is { } identity)
                {
                    _ = identity.Retire();
                    drawIdentity = null;
                }
            }
        }
    }
}
