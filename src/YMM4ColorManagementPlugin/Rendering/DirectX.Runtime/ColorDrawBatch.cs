using System.Diagnostics;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal interface IColorDrawTransform
    {
        ID2D1Image BorrowDrawOutput(ColorGraphicsSession session, scoped ColorGraphView source);
        void EndDrawUse(bool isolate);
    }

    // RunDraw と外部所有の描画で、同じ実ターゲットへの提出を資源返却の境界にする。
    internal sealed class ColorDrawBatch(ColorGraphicsSession session) : IColorDrawBatch, IDisposable
    {
        private readonly List<SourceUse> sources = [];
        private readonly Dictionary<IColorDrawTransform, NodeUse> nodes = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<nint, ID2D1Image> retainedImages = [];
        private readonly List<Action<bool>> retire = [];
        private bool needsCompletion, finished, drawAttempted;

        public ID2D1DeviceContext DeviceContext => session.DeviceContext;

        public void DrawImage(scoped ColorGraphView source, IColorTransformNode transform, ColorDrawOptions? options)
            => Draw(TrackImage(source, transform), source.Info.ImageInfo.Precision, options);

        public void DrawImage(scoped ColorGraphView source, ID2D1Image image, ColorDrawOptions? options)
            => Draw(TrackImage(source, image), source.Info.ImageInfo.Precision, options);

        private void Draw(ID2D1Image image, DrawPrecision? precision, ColorDrawOptions? options)
        {
            var context = DeviceContext;
            RawRectF? rectangle = options?.SourceRectangle is { } bounds
                ? new RawRectF(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom)
                : null;
            var original = context.Transform;
            var controls = context.RenderingControls;
            bool useFloat32 = precision == DrawPrecision.Float32 && controls.BufferPrecision != BufferPrecision.PerChannel32Float;
            if (options?.ImageToTarget is { } imageToTarget)
            {
                context.Transform = imageToTarget;
            }

            try
            {
                if (useFloat32)
                {
                    context.RenderingControls = new RenderingControls
                    {
                        BufferPrecision = BufferPrecision.PerChannel32Float,
                        TileSize = controls.TileSize,
                    };
                }

                context.DrawImage(image, options?.TargetOffset, rectangle,
                    options?.Interpolation ?? InterpolationMode.Linear, options?.Composite ?? CompositeMode.SourceOver);
            }
            finally
            {
                if (useFloat32)
                {
                    context.RenderingControls = controls;
                }

                if (options?.ImageToTarget is not null)
                {
                    context.Transform = original;
                }
            }
        }

        internal ID2D1Image TrackImage(scoped ColorGraphView source, IColorTransformNode transform)
        {
            ArgumentNullException.ThrowIfNull(transform);
            ValidateSource(source);
            if (transform is not IColorDrawTransform node)
            {
                throw new ArgumentException("この描画セッションで作成した色変換ノードが必要です。", nameof(transform));
            }

            if (!nodes.TryGetValue(node, out var use))
            {
                var image = node.BorrowDrawOutput(session, source);
                use = new NodeUse(image, source.BorrowedImage.NativePointer);
                try
                {
                    AddSource(source);
                    nodes.Add(node, use);
                    retire.Add(node.EndDrawUse);
                }
                catch
                {
                    nodes.Remove(node);
                    node.EndDrawUse(isolate: false);
                    throw;
                }
            }
            else
            {
                if (use.Input != source.BorrowedImage.NativePointer)
                {
                    throw new ArgumentException("同じ色変換ノードを別のグラフに使うには、現在の描画を提出してください。", nameof(source));
                }

                AddSource(source);
            }

            drawAttempted = true;
            return use.Output;
        }

        internal void TrackSource(scoped ColorGraphView source)
        {
            ValidateSource(source);
            AddSource(source);
        }

        internal ID2D1Image TrackImage(scoped ColorGraphView source, ID2D1Image derivedImage)
        {
            ArgumentNullException.ThrowIfNull(derivedImage);
            ObjectDisposedException.ThrowIf(derivedImage.NativePointer == 0, derivedImage);
            ValidateSource(source);
            AddSource(source);

            if (!retainedImages.ContainsKey(derivedImage.NativePointer))
            {
                var retained = derivedImage.QueryInterface<ID2D1Image>();
                try
                {
                    retainedImages.Add(derivedImage.NativePointer, retained);
                    retire.Add(isolate => ReleaseImage(retained, isolate));
                }
                catch
                {
                    retainedImages.Remove(derivedImage.NativePointer);
                    retained.Dispose();
                    throw;
                }
            }

            drawAttempted = true;
            return derivedImage;
        }

        internal void TrackRetirement(Action<bool> release)
        {
            ArgumentNullException.ThrowIfNull(release);
            RequireOpen();
            retire.Add(release);
        }

        internal void TrackTarget(ID2D1Bitmap1 target)
        {
            var retained = target.QueryInterface<ID2D1Image>();
            try
            {
                TrackRetirement(isolate => ReleaseImage(retained, isolate));
            }
            catch
            {
                retained.Dispose();
                throw;
            }
        }

        private void ValidateSource(scoped ColorGraphView source)
        {
            RequireOpen();
            if (source.BorrowedImage is not { NativePointer: not 0 })
            {
                throw new ArgumentException("描画するグラフがありません。", nameof(source));
            }

            if (source.DrawSession is { } owner && !ReferenceEquals(owner, session))
            {
                throw new ArgumentException("グラフと描画先には同じ描画セッションが必要です。", nameof(source));
            }
        }

        private void AddSource(scoped ColorGraphView source)
        {
            var use = new SourceUse(source.OnSubmitted, source.OnUnprovenSubmission, source.OnDrawCancelled);
            if (!sources.Contains(use))
            {
                sources.Add(use);
            }

            needsCompletion |= source.RequiresGpuCompletion;
        }

        private void RequireOpen()
        {
            ObjectDisposedException.ThrowIf(finished, this);
            if (!session.IsDrawingThread)
            {
                throw new InvalidOperationException("描画は開始したスレッドで実行してください。");
            }
        }

        internal ColorStatus Finish(Result? endDraw, bool mayHaveSubmitted) => Finish(endDraw, mayHaveSubmitted, out _);

        internal ColorStatus Finish(Result? endDraw, bool mayHaveSubmitted, out ExecutionContextStamp? completedQueue,
            bool checkGeneration = false)
        {
            RequireOpen();
            finished = true;
            completedQueue = null;
            var status = endDraw is { } result
                ? result.Success ? ColorStatus.Success : ColorGraphicsSession.FromNativeError(result.Code)
                : mayHaveSubmitted ? ColorStatus.Failed : ColorStatus.Cancelled;
            if (checkGeneration && status == ColorStatus.Success)
            {
                // EndDraw が成功しても、別世代のキューで元の提出の完了は証明できない。
                try { status = session.CheckAccess(); }
                catch (ObjectDisposedException) { status = ColorStatus.Stopped; }
                catch (SharpGenException error) { status = ColorGraphicsSession.FromNativeError(error.HResult); }
                catch (Exception error)
                {
                    Trace.TraceError("Draw context validation failed. {0}", error);
                    status = ColorStatus.Failed;
                }
            }

            bool submitted = mayHaveSubmitted && status == ColorStatus.Success;
            bool isolate = mayHaveSubmitted && !submitted;
            try
            {
                if (submitted && needsCompletion)
                {
                    status = session.CompleteGraphRead(out completedQueue);
                    isolate = status != ColorStatus.Success;
                }

                for (int i = retire.Count - 1; i >= 0; i--)
                {
                    try { retire[i](isolate); }
                    catch (Exception error)
                    {
                        status = ColorStatus.Failed;
                        Trace.TraceError("Color draw dependency cleanup failed. {0}", error);
                    }
                }

                for (int i = sources.Count - 1; i >= 0; i--)
                {
                    var source = sources[i];
                    var finish = isolate ? source.Isolate : submitted ? source.Submitted : source.Cancelled;
                    try { finish?.Invoke(); }
                    catch (Exception error)
                    {
                        status = ColorStatus.Failed;
                        Trace.TraceError("Color draw source cleanup failed. {0}", error);
                    }
                }

                return status;
            }
            finally
            {
                retire.Clear();
                sources.Clear();
                nodes.Clear();
                retainedImages.Clear();
                session.EndDrawBatch(status == ColorStatus.Cancelled ? null : status);
            }
        }

        public void Dispose()
        {
            if (!finished)
            {
                _ = Finish(endDraw: null, mayHaveSubmitted: drawAttempted);
            }
        }

        private static void ReleaseImage(ID2D1Image image, bool isolate)
        {
            if (isolate)
            {
                NativeResourceIsolation.Retain([image]);
            }
            else
            {
                image.Dispose();
            }
        }

        private readonly record struct SourceUse(Action? Submitted, Action? Isolate, Action? Cancelled);
        private readonly record struct NodeUse(ID2D1Image Output, nint Input);
    }
}
