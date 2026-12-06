using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation
{
    /// <summary>一つの表示ターゲットと利用側の同期 Draw を扱います。
    /// 元のルートの完了確認が、実際のキュー上の変換と利用側の処理を対象にします。
    /// 利用側のコールバック終了後は、ネイティブ画像を評価できません。</summary>
    /// <summary>現在の共有 Draw の合成結果を借り、描画完了または中止まで保持します。</summary>
    internal delegate CompositeFrameStatus DirectXCompositeFrameAcquire(Action<ICompositeFrameReadScope> callback, out ICompositeFrameSubmission? submission);

    internal sealed partial class DirectXPreviewSubmission : IDisposable
    {
        private static readonly object retentionGate = new(); private static readonly HashSet<DirectXPreviewSubmission> retained = [];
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
        private ID2D1Image? nativeDrawImage;

        private ColorDrawScope? typedDraw;
        private ID2D1DeviceContext? context; private ID2D1Bitmap1? target; private ID2D1CommandList? output; private ID2D1Image? canonicalView; private ICompositeFrameSubmission? submission;
        private enum DeliveryMode
        {
            Immediate, Prepared, NativeDraw
        }
        private readonly DeliveryMode delivery;
        private bool IsPrepared => delivery != DeliveryMode.Immediate;
        private bool UsesNativeDrawCompletion => delivery == DeliveryMode.NativeDraw;
        private bool started, terminal, producerComplete, tailEnqueued;
        private DirectXCompletionMarker? consumerMarker;
        internal bool ConsumerCompleted
        {
            get; private set;
        }
        internal bool Returned
        {
            get; private set;
        }
        internal static Action<DirectXPreviewSubmission>? AfterConsumerMarkerAcquireForTests;
        internal Action? BeforeConsumerMarkerCleanupForTests;
        internal static Action? BeforeCanonicalViewCleanupForTests;
        internal bool HoldConsumerProofForTests;
        internal nint RetainedContextPointerForTests => context?.NativePointer ?? 0;
        internal ID2D1Image PreparedOutput => IsPrepared && producerComplete && !terminal ? output ?? (ID2D1Image)target! : throw new InvalidOperationException("Prepared display output is not ready.");
        // 同じコンテキスト上の、対応するネイティブ Draw だけがこの出力を評価できる。
        // GPU 完了済みの公開画像は作らず、資源を返却する権限も付与しない。
        internal ID2D1Image QueuedNativeOutput => UsesNativeDrawCompletion && started && !terminal ? nativeDrawImage ?? output ?? (ID2D1Image)target! : throw new InvalidOperationException("Native display output is not ready.");
        private DirectXPreviewSurfaceResources? surfaces;
        private ColorEncodingDrawing? workingDecode;
        private readonly List<DirectXBitmapAllocation> ownedBitmaps = [];
        private DirectXBitmapAllocation ReserveBitmap(ID2D1DeviceContext context, TimelineFrameBounds canvas, Format format)
        {
            var bitmap = DirectXBitmapAllocation.Reserve(context, canvas.Width, canvas.Height, format, capacity: identity.MemoryBudget);
            ownedBitmaps.Add(bitmap);
            return bitmap;
        }
        private DirectXPreviewSubmission(DirectXFrameIdentityOwner identity, DeliveryMode delivery)
        {
            this.identity = identity;
            stamp = identity.Stamp;
            this.delivery = delivery;
        }
        // 入力はすべて借用する。結果が所有するのは派生ネイティブ資源、
        // 独立したコンテキスト参照、既存プレゼンターの一回の発行だけ。
        internal static CompositeFrameStatus TrySubmit(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, PixelFormat outputFormat, Action<ID2D1Image, Action<ID2D1Image>> encode, Action<ID2D1Image> consumer, out DirectXPreviewSubmission? result, DirectXPreviewSurfaceResources? reusableSurfaces = null)
            => TryCreate(presenter, source, info, canvas, identity, context, outputFormat, encode, consumer, out result, reusableSurfaces, DeliveryMode.Immediate);
        internal static CompositeFrameStatus TryPrepare(ICompositeFramePresenter presenter, HostObjectId source, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, PixelFormat outputFormat, Action<ID2D1Image, Action<ID2D1Image>> encode, out DirectXPreviewSubmission? result, DirectXPreviewSurfaceResources? reusableSurfaces = null)
            => TryCreate(presenter, source, info, canvas, identity, context, outputFormat, encode, null, out result, reusableSurfaces, DeliveryMode.Prepared);
        internal static CompositeFrameStatus TryPrepareNative(DirectXCompositeFrameAcquire acquire, CompositeFrameInfo info, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, PixelFormat outputFormat, Action<ID2D1Image, Action<ID2D1Image>> encode,
            out DirectXPreviewSubmission? result, DirectXPreviewSurfaceResources? reusableSurfaces = null, bool drawDirectly = false)
            => TryCreate(null!, info.Info.Frame.Source, info, canvas, identity, context, outputFormat, encode, null, out result, reusableSurfaces, DeliveryMode.NativeDraw, acquire, drawDirectly);

        internal static CompositeFrameStatus TryPrepareTyped(UpdatedTimelineDrawFrame metadata,
            IColorGraphicsSession session, FrameLease frame, ID2D1DeviceContext context, PixelFormat outputFormat,
            Action<ID2D1Image, Action<ID2D1Image>> encode, out DirectXPreviewSubmission? result,
            DirectXPreviewSurfaceResources surfaces, bool drawDirectly)
            => TryCreate(null!, metadata.Frame.Info.Frame.Source, metadata.Frame, metadata.Canvas, metadata.Identity,
                context, outputFormat, encode, null, out result, surfaces, DeliveryMode.NativeDraw,
                drawDirectly: drawDirectly, typedSession: session, typedInput: frame);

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

                if (UsesNativeDrawCompletion)
                {
                    return CompositeFrameStatus.Unavailable; // 完了位置は、実際のネイティブ Draw の終了点に対応する。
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
                    if (IsPrepared)
                    {
                        producerComplete = true;
                        submission = null;
                        BeforeCanonicalViewCleanupForTests?.Invoke();
                        canonicalView?.Dispose();
                        canonicalView = null;
                        workingDecode?.Dispose();
                        workingDecode?.ReturnRegistration();
                        workingDecode = null;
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

                var errors = new List<Exception>();
                foreach (var bitmap in ownedBitmaps)
                {
                    try
                    {
                        bitmap.IsolateMemory();
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                try
                {
                    surfaces?.Isolate();
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    consumerMarker?.Abandon();
                }
                catch (Exception error) { errors.Add(error); }
                if (!producerComplete && Environment.CurrentManagedThreadId == thread)
                {
                    try
                    {
                        typedDraw?.AbortDraw();
                        typedDraw?.Dispose();
                        typedDraw = null;

                        submission?.GpuUse.ReportCompletionUnknown(reason);
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException("Preview display isolation failed.", errors);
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

                if (!IsPrepared || !UsesNativeDrawCompletion && !producerComplete)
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
                    return UsesNativeDrawCompletion ? CompleteNativeConsumer() : CompletePreparedConsumer();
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
        // スレッド、準備状態、デバイスを確認した後、発行用ロック内で呼び出す。
        private CompositeFrameStatus CompleteNativeConsumer()
        {
            if (typedDraw is { } draw)
            {
                if (!tailEnqueued)
                {
                    var submitted = DrawStatus(draw.CompleteDraw());
                    if (submitted != CompositeFrameStatus.Success)
                    {
                        return FinishNativeConsumer(submitted);
                    }
                    tailEnqueued = true;
                }
                if (HoldConsumerProofForTests || !draw.Completion.IsCompleted)
                {
                    return CompositeFrameStatus.Busy;
                }

                return FinishNativeConsumer(DrawStatus(draw.Completion.GetAwaiter().GetResult()));
            }


            if (!tailEnqueued)
            {
                var queued = submission!.EndDraw(true, true);
                if (queued != CompositeFrameStatus.Success)
                {
                    Abandon(queued);
                    return queued;
                }
                tailEnqueued = true;
            }
            if (HoldConsumerProofForTests)
            {
                return CompositeFrameStatus.Busy;
            }

            return FinishNativeConsumer(submission!.GpuUse.ReportCompleted(stamp));
        }

        private static CompositeFrameStatus DrawStatus(ColorStatus status) => status switch
        {
            ColorStatus.Success => CompositeFrameStatus.Success,
            ColorStatus.Busy => CompositeFrameStatus.Busy,
            ColorStatus.WrongThread => CompositeFrameStatus.WrongThread,
            ColorStatus.WrongDevice => CompositeFrameStatus.WrongDevice,
            ColorStatus.DeviceLost => CompositeFrameStatus.DeviceLost,
            ColorStatus.TimedOut => CompositeFrameStatus.Timeout,
            ColorStatus.ResourceLimit => CompositeFrameStatus.ResourceLimit,
            _ => CompositeFrameStatus.Unavailable,
        };

        private CompositeFrameStatus FinishNativeConsumer(CompositeFrameStatus completed)
        {
            if (completed == CompositeFrameStatus.Busy)
            {
                return completed;
            }

            if (completed != CompositeFrameStatus.Success)
            {
                Abandon(completed);
                return completed;
            }
            producerComplete = ConsumerCompleted = true;

            submission = null;
            terminal = true;
            Release();
            return CompositeFrameStatus.Success;
        }
        private CompositeFrameStatus CompletePreparedConsumer()
        {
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
        private void Release()
        {
            var errors = new List<Exception>();
            try
            {
                typedDraw?.Dispose();
                typedDraw = null;
                BeforeConsumerMarkerCleanupForTests?.Invoke();
                consumerMarker?.DisposeImagePreparation();
                consumerMarker = null;
            }
            catch (Exception error) { errors.Add(error); }
            foreach (var resource in new IDisposable?[] { nativeDrawImage, output, canonicalView, workingDecode, context }.Concat(ownedBitmaps.AsEnumerable().Reverse()))
            {
                try
                {
                    resource?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count == 0)
            {
                try
                {
                    workingDecode?.ReturnRegistration();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count != 0)
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                throw new AggregateException("Preview display native cleanup failed.", errors);
            }
            surfaces?.Complete();
            surfaces = null;
            ownedBitmaps.Clear();
            nativeDrawImage = null;
            output = null;
            canonicalView = null;
            workingDecode = null;
            target = null;
            context = null;
            submission = null;
            Returned = true;
        }
        public void Dispose() => Abandon(CompositeFrameStatus.Cancelled);
    }
}
