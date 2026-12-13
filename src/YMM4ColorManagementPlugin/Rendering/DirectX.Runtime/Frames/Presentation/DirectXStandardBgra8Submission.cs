using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    /// <summary>一つの標準 SDR ターゲットと利用側の同期 Draw を扱います。
    /// 元のルートの完了確認が、実際のキュー上の変換と利用側の処理を対象にします。
    /// 利用側のコールバック終了後は、ネイティブ画像を評価できません。</summary>
    internal sealed class DirectXStandardBgra8Submission : IDisposable
    {
        private enum Delivery
        {
            ProjectOutput, WorkingPreview, SrgbPreview, TimelineImage, TimelineBitmap
        }

        private static readonly object retentionGate = new(); private static readonly HashSet<DirectXStandardBgra8Submission> retained = [];
        internal static int RetainedCountForTests
        {
            get
            {
                lock (retentionGate)
                {
                    return retained.Count;
                }
            }
        }
        private readonly object gate = new(); private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly DirectXFrameIdentityOwner identity; private readonly ExecutionContextStamp stamp;
        private ID2D1DeviceContext? context; private ID2D1Bitmap1? target; private ID2D1CommandList? output; private ICompositeFrameSubmission? submission;
        private ColorEncodingDrawing? quantizer;
        private bool started, terminal, prepared, producerComplete;
        private DirectXCompletionMarker? consumerMarker;
        internal bool ConsumerCompleted
        {
            get; private set;
        }
        internal bool Returned
        {
            get; private set;
        }
        internal static Action<DirectXStandardBgra8Submission>? AfterConsumerMarkerAcquireForTests;
        internal static Func<bool>? AllowDirectWriterDrawForTests;
        internal static Func<bool>? AllowDirectSnapshotDrawForTests;
        internal Action? BeforeConsumerMarkerCleanupForTests;
        internal bool HoldConsumerProofForTests;
        internal nint RetainedContextPointerForTests => context?.NativePointer ?? 0;
        internal ID2D1Image PreparedOutput => prepared && producerComplete && !terminal ? (ID2D1Image?)output ?? target! : throw new InvalidOperationException("Prepared SDR output is not ready.");
        private readonly List<DirectXBitmapAllocation> ownedBitmaps = [];
        private DirectXBitmapAllocation ReserveBitmap(ID2D1DeviceContext context, TimelineFrameBounds canvas, Format format)
        {
            var bitmap = DirectXBitmapAllocation.Reserve(context, canvas.Width, canvas.Height, format, capacity: identity.MemoryBudget);
            ownedBitmaps.Add(bitmap);
            return bitmap;
        }
        private ID2D1Bitmap1 CreateBitmap(ID2D1DeviceContext context, TimelineFrameBounds canvas, Format format)
        {
            var bitmap = ReserveBitmap(context, canvas, format);
            bitmap.Allocate(context);
            return bitmap.Bitmap;
        }
        private DirectXStandardBgra8Submission(DirectXFrameIdentityOwner identity)
        {
            this.identity = identity;
            stamp = identity.Stamp;
        }
        // 入力はすべて借用する。結果が所有するのは派生ネイティブ資源、
        // 独立したコンテキスト参照、既存プレゼンターの一回の発行だけ。
        internal static CompositeFrameStatus TrySubmit(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, Action<ID2D1Image> consumer, out DirectXStandardBgra8Submission? result,
            Action<bool>? reportFailure = null, DirectXCompositeFrameAcquire? nativeAcquire = null, ID2D1Bitmap? writerTarget = null,
            ID2D1Bitmap? snapshotTarget = null)
            => TryCreate(presenter, source, info, canvas, identity, context, consumer, out result, reportFailure, false, nativeAcquire,
                writerTarget: writerTarget, snapshotTarget: snapshotTarget);
        internal static CompositeFrameStatus TryPrepare(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, out DirectXStandardBgra8Submission? result, Action<bool>? reportFailure = null, DirectXCompositeFrameAcquire? nativeAcquire = null)
            => TryCreate(presenter, source, info, canvas, identity, context, null, out result, reportFailure, true, nativeAcquire);
        internal static CompositeFrameStatus TryPrepareWorking(ICompositeFramePresenter presenter, HostObjectId source,
            CompositeFrameInfo info, TimelineFrameBounds canvas, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
            out DirectXStandardBgra8Submission? result, DirectXCompositeFrameAcquire? nativeAcquire, bool convertToSrgb = false)
            => TryCreate(presenter, source, info, canvas, identity, context, null, out result, null, true, nativeAcquire,
                convertToSrgb && info.Info.PixelEncoding.Definition?.Id != "bt709-d65-srgb"
                    ? Delivery.SrgbPreview : Delivery.WorkingPreview);

        internal static ID2D1Image CaptureWorking(ICompositeFramePresenter presenter, CompositeFrameInfo info,
            TimelineFrameBounds canvas, DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, bool bitmap,
            DirectXCompositeFrameAcquire? nativeAcquire = null)
        {
            ID2D1Image? captured = null;
            try
            {
                var status = TryCreate(presenter, info.Info.Frame.Source, info, canvas, identity, context,
                    image => captured = bitmap ? image.QueryInterface<ID2D1Bitmap1>() : image.QueryInterface<ID2D1Image>(),
                    out var submission, null, false, nativeAcquire, bitmap ? Delivery.TimelineBitmap : Delivery.TimelineImage);
                using var owned = submission;
                if (status != CompositeFrameStatus.Success || owned is null)
                {
                    throw new InvalidOperationException("The standard timeline image could not be rendered: " + status);
                }

                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                while ((status = owned.Poll()) == CompositeFrameStatus.Busy)
                {
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("The standard timeline image did not finish on the GPU.");
                    }

                    Thread.Yield();
                }
                if (status != CompositeFrameStatus.Success || captured is null)
                {
                    throw new InvalidOperationException("The standard timeline image did not complete: " + status);
                }

                var result = captured;
                captured = null;
                return result;
            }
            finally { captured?.Dispose(); }
        }

        private static CompositeFrameStatus TryCreate(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, Action<ID2D1Image>? consumer, out DirectXStandardBgra8Submission? result, Action<bool>? reportFailure, bool prepare, DirectXCompositeFrameAcquire? nativeAcquire = null,
            Delivery delivery = Delivery.ProjectOutput, ID2D1Bitmap? writerTarget = null, ID2D1Bitmap? snapshotTarget = null)
        {
            if (!prepare)
            {
                ArgumentNullException.ThrowIfNull(consumer);
            }

            result = null;
            if (!canvas.IsValid)
            {
                throw new ArgumentOutOfRangeException(nameof(canvas));
            }

            var item = new DirectXStandardBgra8Submission(identity) { prepared = prepare };
            try
            {
                if (info.Info.Context != identity.Stamp || !identity.IsCurrent(context))
                {
                    item.Release();
                    return CompositeFrameStatus.WrongDevice;
                }
                if (info.Info.Stage != FrameStage.WorkingRgb || info.ProcessingGeneration <= 0)
                {
                    throw new NotSupportedException("Working RGB standard delivery is required.");
                }

                CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? value) =>
                    nativeAcquire is null ? presenter.TryUseCurrentFrame(source, info.Info.Frame, info.Info.Context, callback, out value) : nativeAcquire(callback, out value);
                var status = Acquire(scope =>
                {
                    if (!ReferenceEquals(scope.Info, info))
                    {
                        throw new InvalidOperationException("Standard SDR delivery metadata changed before exact root claim.");
                    }

                    item.context = identity.RetainContext(context);
                    if (prepare)
                    {
                        item.consumerMarker = DirectXCompletionMarker.Acquire(identity, context);
                        AfterConsumerMarkerAcquireForTests?.Invoke(item);
                    }

                    var canvasBounds = new FrameBounds(-canvas.Width / 2f, -canvas.Height / 2f, canvas.Width / 2f, canvas.Height / 2f);
                    if (delivery is not (Delivery.ProjectOutput or Delivery.SrgbPreview))
                    {
                        DirectXFrameAccess.BorrowComposite(scope, context, (image, _) =>
                        {
                            var visible = !FrameRasterGeometry.IsEmpty(info.Info.SemanticBounds);
                            var bounds = delivery == Delivery.TimelineImage
                                ? visible ? info.Info.RasterBounds : default
                                : canvasBounds;
                            item.Render(context, visible ? image : null, bounds,
                                bitmapOnly: delivery == Delivery.TimelineBitmap);
                            if (!prepare)
                            {
                                consumer!((ID2D1Image?)item.output ?? item.target!);
                            }
                        });
                        return;
                    }

                    if (FrameRasterGeometry.IsEmpty(CompositeRgbRequests.ProjectIntersection(info, canvas)))
                    {
                        item.target = item.CreateBitmap(context, canvas, Format.B8G8R8A8_UNorm);
                        using var previous = context.Target;
                        context.Target = item.target;
                        item.started = true;
                        try
                        {
                            context.BeginDraw();
                            try
                            {
                                context.Clear(new Color4());
                            }
                            finally { context.EndDraw().CheckError(); }
                        }
                        finally { context.Target = previous; }
                        if (!prepare)
                        {
                            consumer!(item.target);
                        }

                        return;
                    }
                    if (scope is not IRgbFrameAccess access)
                    {
                        throw new InvalidOperationException("Project RGB access is unavailable.");
                    }

                    var request = delivery == Delivery.SrgbPreview ? CompositeRgbRequests.PreviewSrgb(info)
                        : CompositeRgbRequests.ProjectOutput(info, canvas);
                    if (!access.TryAcquireFrame(request, out var encoded, out var accepted, out var reason))
                    {
                        throw new InvalidOperationException("Project RGB delivery rejected: " + reason);
                    }

                    using (encoded)
                    {
                        if (!accepted!.Matches(encoded!))
                        {
                            throw new InvalidOperationException("Project RGB acceptance changed.");
                        }

                        DirectXRgbFrames.BorrowImage(scope, encoded!, context, image =>
                        {
                            if (CanDrawToStandardTarget(context, writerTarget, snapshotTarget, canvas, canvasBounds, accepted.Actual))
                            {
                                reportFailure?.Invoke(false);
                                item.DrawQuantizedInput(context, image, consumer!);
                                return;
                            }

                            item.Render(context, image, canvasBounds, bitmapOnly: false, roundWriterPixels: delivery == Delivery.ProjectOutput);
                            if (!prepare)
                            {
                                reportFailure?.Invoke(false);
                                consumer!(item.output!);
                            }
                        });
                    }
                    return;
                }, out item.submission);
                if (status != CompositeFrameStatus.Success)
                {
                    if (item.started)
                    {
                        item.Abandon(status);
                    }
                    else
                    {
                        item.Release();
                    }

                    return status;
                }
                status = item.submission!.EndDraw(true, true);
                if (status != CompositeFrameStatus.Success)
                {
                    item.Abandon(status);
                    return status;
                }
                result = item;
                return CompositeFrameStatus.Success;
            }
            catch (Exception primary)
            {
                try
                {
                    if (item.started)
                    {
                        item.Abandon(CompositeFrameStatus.DeviceLost);
                    }
                    else
                    {
                        item.Release();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        private static bool CanDrawToStandardTarget(ID2D1DeviceContext context, ID2D1Bitmap? writerTarget, ID2D1Bitmap? snapshotTarget,
            TimelineFrameBounds canvas, FrameBounds canvasBounds, ColorFrameInfo frame)
        {
            var target = writerTarget ?? snapshotTarget;
            if (target is null)
            {
                return false;
            }

            // 最初の量子化描画と YMM4 の最終描画で座標が同じ画素格子にあることを確認する。
            // 静止画の標準 SourceOver は量子化済みの画素を透明または黒の背景に重ねる。
            // 画素格子や描画条件が異なる場合は、従来どおり中間面を経由する。
            var snapshot = writerTarget is null;
            var expectedFormat = snapshot ? Format.R8G8B8A8_UNorm : Format.B8G8R8A8_UNorm;
            var blend = context.PrimitiveBlend;
            context.GetDpi(out var dpiX, out var dpiY);
            var format = target.PixelFormat;
            var size = target.Size;
            var pixels = target.PixelSize;
            var bounds = frame.DrawingBounds;
            return context.Transform == Matrix3x2.Identity && dpiX == 96 && dpiY == 96
                && (snapshot ? blend == PrimitiveBlend.SourceOver : blend is PrimitiveBlend.SourceOver or PrimitiveBlend.Copy)
                && format.Format == expectedFormat && format.AlphaMode == Vortice.DCommon.AlphaMode.Premultiplied
                && pixels.Width == canvas.Width && pixels.Height == canvas.Height
                && size.Width == canvas.Width && size.Height == canvas.Height
                && IsPixelBoundary(bounds.Left - canvasBounds.Left) && IsPixelBoundary(bounds.Right - canvasBounds.Left)
                && IsPixelBoundary(bounds.Top - canvasBounds.Top) && IsPixelBoundary(bounds.Bottom - canvasBounds.Top)
                && ((snapshot ? AllowDirectSnapshotDrawForTests : AllowDirectWriterDrawForTests)?.Invoke() ?? true);

            static bool IsPixelBoundary(float coordinate) => float.IsFinite(coordinate) && coordinate == MathF.Truncate(coordinate);
        }

        private void DrawQuantizedInput(ID2D1DeviceContext context, ID2D1Image image, Action<ID2D1Image> draw)
        {
            using var rounded = QuantizeWriterInput(context, image);
            var controls = context.RenderingControls;
            try
            {
                context.RenderingControls = new()
                {
                    BufferPrecision = BufferPrecision.PerChannel32Float,
                    TileSize = controls.TileSize
                };
                // 利用側が最終面を消去して DrawImage を行う。RGB は量子化時にアルファで制限済み。
                started = true;
                draw(rounded);
            }
            finally { context.RenderingControls = controls; }
        }

        private ID2D1Image QuantizeWriterInput(ID2D1DeviceContext context, ID2D1Image image)
        {
            quantizer = ColorEncodingDrawing.CreateBgra8WriterQuantizer(context);
            quantizer.Effect.SetInput(0, image, true);
            return quantizer.Effect.Output;
        }

        private void Render(ID2D1DeviceContext context, ID2D1Image? image, FrameBounds bounds, bool bitmapOnly, bool roundWriterPixels = false)
        {
            if (!FrameRasterGeometry.IsEmpty(bounds))
            {
                target = CreateBitmap(context, new(checked((int)(bounds.Right - bounds.Left)),
                    checked((int)(bounds.Bottom - bounds.Top))), Format.B8G8R8A8_UNorm);
            }

            if (!bitmapOnly)
            {
                output = context.CreateCommandList();
            }

            using var roundedOutput = roundWriterPixels && image is not null ? QuantizeWriterInput(context, image) : null;

            using var previous = context.Target;
            var transform = context.Transform;
            var unit = context.UnitMode;
            var controls = context.RenderingControls;
            var blend = context.PrimitiveBlend;
            context.GetDpi(out var dpiX, out var dpiY);
            try
            {
                context.Transform = Matrix3x2.Identity;
                context.UnitMode = UnitMode.Pixels;
                context.SetDpi(96, 96);
                context.PrimitiveBlend = bitmapOnly ? PrimitiveBlend.SourceOver : PrimitiveBlend.Copy;
                context.RenderingControls = new()
                {
                    BufferPrecision = BufferPrecision.PerChannel32Float,
                    TileSize = controls.TileSize
                };
                if (target is not null)
                {
                    context.Target = target;
                    started = true;
                    context.BeginDraw();
                    try
                    {
                        context.Clear(new Color4(0, 0, 0, bitmapOnly ? 1 : 0));
                        if (image is not null)
                        {
                            context.DrawImage(roundedOutput ?? image, new Vector2(-bounds.Left, -bounds.Top));
                        }
                    }
                    finally { context.EndDraw().CheckError(); }
                }
                if (output is not null)
                {
                    context.Target = output;
                    started = true;
                    context.BeginDraw();
                    try
                    {
                        if (target is not null)
                        {
                            context.DrawImage(target, new Vector2(bounds.Left, bounds.Top));
                        }
                    }
                    finally { context.EndDraw().CheckError(); }
                    output.Close();
                }
            }
            finally
            {
                context.Target = previous;
                context.Transform = transform;
                context.UnitMode = unit;
                context.PrimitiveBlend = blend;
                context.RenderingControls = controls;
                context.SetDpi(dpiX, dpiY);
            }
        }
        internal CompositeFrameStatus Poll()
        {
            if (Environment.CurrentManagedThreadId != thread)
            {
                return CompositeFrameStatus.WrongThread;
            }

            lock (gate)
            {
                if (terminal)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (producerComplete)
                {
                    return CompositeFrameStatus.Success;
                }

                try
                {
                    if (context is null || !identity.IsCurrent(context))
                    {
                        Abandon(CompositeFrameStatus.DeviceLost);
                        return CompositeFrameStatus.DeviceLost;
                    }
                    var status = submission!.GpuUse.ReportCompleted(stamp);
                    if (status == CompositeFrameStatus.Busy)
                    {
                        return status;
                    }

                    if (status != CompositeFrameStatus.Success)
                    {
                        Abandon(status);
                        return status;
                    }
                    if (prepared)
                    {
                        producerComplete = true;
                        submission = null;
                        return CompositeFrameStatus.Success;
                    }
                    terminal = true;
                    Release();
                    return CompositeFrameStatus.Success;
                }
                catch (Exception primary)
                {
                    if (!terminal)
                    {
                        try
                        {
                            Abandon(CompositeFrameStatus.DeviceLost);
                        }
                        catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    }

                    throw;
                }
            }
        }
        internal void Abandon(CompositeFrameStatus reason)
        {
            lock (gate)
            {
                if (terminal)
                {
                    return;
                }

                terminal = true;
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                foreach (var bitmap in ownedBitmaps)
                {
                    bitmap.IsolateMemory();
                }

                consumerMarker?.Abandon();
                if (!producerComplete && Environment.CurrentManagedThreadId == thread)
                {
                    submission?.GpuUse.ReportCompletionUnknown(reason);
                }
            }
        }
        internal CompositeFrameStatus CompleteConsumer()
        {
            if (Environment.CurrentManagedThreadId != thread)
            {
                return CompositeFrameStatus.WrongThread;
            }

            lock (gate)
            {
                if (terminal)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (!prepared || !producerComplete)
                {
                    return CompositeFrameStatus.Busy;
                }

                try
                {
                    if (context is null || !identity.IsCurrent(context))
                    {
                        Abandon(CompositeFrameStatus.DeviceLost);
                        return CompositeFrameStatus.DeviceLost;
                    }
                    var status = consumerMarker!.Enqueue(stamp);
                    if (status == CompositeFrameStatus.Success && HoldConsumerProofForTests)
                    {
                        return CompositeFrameStatus.Busy;
                    }

                    if (status == CompositeFrameStatus.Success)
                    {
                        status = consumerMarker.Poll(stamp);
                    }

                    if (status == CompositeFrameStatus.Busy)
                    {
                        return status;
                    }

                    if (status != CompositeFrameStatus.Success)
                    {
                        Abandon(status);
                        return status;
                    }
                    ConsumerCompleted = true;
                    consumerMarker.Dispose();
                    consumerMarker = null;
                    terminal = true;
                    Release();
                    return CompositeFrameStatus.Success;
                }
                catch (Exception primary)
                {
                    try
                    {
                        if (!terminal)
                        {
                            Abandon(CompositeFrameStatus.DeviceLost);
                        }
                    }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    throw;
                }
            }
        }
        private void Release()
        {
            var errors = new List<Exception>();
            try
            {
                BeforeConsumerMarkerCleanupForTests?.Invoke();
                consumerMarker?.DisposeImagePreparation();
                consumerMarker = null;
            }
            catch (Exception error) { errors.Add(error); }
            foreach (var resource in new IDisposable?[] { output, quantizer, context }.Concat(ownedBitmaps.AsEnumerable().Reverse()))
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                throw new AggregateException("Standard SDR native cleanup failed.", errors);
            }
            ownedBitmaps.Clear();
            output = null;
            quantizer = null;
            target = null;
            context = null;
            submission = null;
            Returned = true;
        }
        public void Dispose() => Abandon(CompositeFrameStatus.Cancelled);
    }
}
