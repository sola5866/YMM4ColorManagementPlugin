using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    // 借用した観測値は中核の対応表から受け取る。この窓口はフレーム表を所有しない。
    internal sealed record CompositeFrameObservation(FrameSourceHandle Source, IColorFrame Root, CompositeFrameInfo Info, int OwnerThread = 0);
    internal sealed record CompositeFrameMetadata(FrameSourceHandle Source, CompositeFrameInfo Info, int OwnerThread, bool NativePreview);
    internal sealed class CompositeFramePresenter(FrameStateOwner frames, Func<HostObjectId, CompositeFrameObservation?> observe) : ICompositeFramePresenter, IDisposable
    {
        internal Func<ICompositeFrameReadScope, IPreviewFrameAccess>? FrameAccessFactory
        {
            get; set;
        }
        internal Action<IColorFrame>? RequireCompletedProducer { get; set; }
        private static readonly object retentionGate = new();
        private static readonly HashSet<CompositeFramePresenter> retained = [];
        private readonly object gate = new();
        private readonly List<object> failedResources = [];
        private readonly List<Exception> failures = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        private bool closed;
        internal Task Completion => completion.Task;
        internal int FailedResourceCount
        {
            get
            {
                lock (gate)
                {
                    return failedResources.Count;
                }
            }
        }
        private bool Enter()
        {
            lock (gate)
            {
                if (closed)
                {
                    return false;
                }

                calls++;
                return true;
            }
        }
        private void Exit()
        {
            lock (gate)
            {
                calls--;
                Complete();
            }
        }
        private void Complete()
        {
            if (!closed || calls != 0)
            {
                return;
            }

            if (failures.Count == 0)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(new AggregateException(failures));
            }
        }
        private bool Open
        {
            get
            {
                lock (gate)
                {
                    return !closed;
                }
            }
        }
        private void Failure(object resource, Exception error)
        {
            lock (gate)
            {
                failedResources.Add(resource);
                failures.Add(error);
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }
        }
        private bool Matches(HostObjectId source, CompositeFrameObservation value) => value.Source.Source == source && value.Info.Info.Frame.Source == source &&
            value.Source.Root == value.Info.Info.Frame.Root && frames.IsPublishedFrame(value.Source, value.Info.Info.Frame, value.Info.Info.Context);
        public CompositeFrameStatus TryGetCurrentFrame(HostObjectId source, out CompositeFrameInfo? info)
        {
            info = null;
            if (!Enter())
            {
                return CompositeFrameStatus.ProviderStopped;
            }

            FrameSourceRead? read = null;
            Exception? primary = null;
            try
            {
                var value = observe(source);
                if (!Open)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (value is null || !Matches(source, value))
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (!frames.TryBeginRead(value.Source, value.Info.Info.Frame, value.Info.Info.Context, out read, true))
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (!FrameBorrow.Matches(value.Info.Info, value.Root.Info) || !Matches(source, value))
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                if (!Open)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                info = value.Info;
                return CompositeFrameStatus.Success;
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                Exception? cleanup = null;
                if (read is not null)
                {
                    try
                    {
                        read.Dispose();
                    }
                    catch (Exception error) { cleanup = error; Failure(read, error); }
                }

                Exit();
                if (cleanup is not null)
                {
                    throw primary is null ? cleanup : new AggregateException("Composite metadata and read cleanup failed.", primary, cleanup);
                }
            }
        }
        public CompositeFrameStatus TryUseCurrentFrame(HostObjectId source, FrameStamp expected, ExecutionContextStamp context,
            Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission)
            => TryUseFrame(source, expected, context, consumer, out submission);
        internal CompositeFrameStatus TryUseCurrentFrameForPresentation(HostObjectId source, FrameStamp expected, ExecutionContextStamp context,
            Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission)
            => TryUseFrame(source, expected, context, consumer, out submission, queuedPresentation: true);
        internal CompositeFrameStatus TryUseNativePreview(HostObjectId source, FrameStamp expected, ExecutionContextStamp context,
            Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission)
            => TryUseFrame(source, expected, context, consumer, out submission, true);
        internal CompositeFrameStatus TryUseNativeSelectedItem(HostObjectId source, FrameStamp expected, ExecutionContextStamp context,
            Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission)
            => TryUseFrame(source, expected, context, consumer, out submission, true, FrameStage.ProcessedRgb);
        internal CompositeFrameStatus TryGetNativePreviewMetadata(HostObjectId source, out CompositeFrameInfo? info)
        {
            var observed = frames.ObserveCompositeMetadata(source);
            info = observed is { NativePreview: true } ? observed.Info : null;
            return info is null ? CompositeFrameStatus.Unavailable : CompositeFrameStatus.Success;
        }
        internal bool IsNativePreviewFrame(HostObjectId source, CompositeFrameInfo info)
            => ReferenceEquals(frames.ObserveNativePreview(source)?.Info, info);
        private CompositeFrameStatus TryUseFrame(HostObjectId source, FrameStamp expected, ExecutionContextStamp context,
            Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission, bool nativePreview = false, FrameStage stage = FrameStage.WorkingRgb,
            bool queuedPresentation = false)
        {
            ArgumentNullException.ThrowIfNull(consumer);
            submission = null;
            if (!Enter())
            {
                return CompositeFrameStatus.ProviderStopped;
            }

            IColorFrame? root = null;
            FrameUpdateClaim? claim = null;
            ReadScope? scope = null;
            Exception? primary = null;
            var accepted = false;
            try
            {
                var value = nativePreview ? frames.ObserveNativePreview(source) : observe(source);
                if (!Open)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (value is null || !Matches(source, value))
                {
                    return CompositeFrameStatus.Unavailable;
                }

                var borrowed = value.Root;
                if (value.Info.ProcessingGeneration <= 0 || value.Info.Info.ColorOrNull is null)
                {
                    return CompositeFrameStatus.UnsupportedStage;
                }

                var info = value.Info;
                var header = info.Info;
                if (value.OwnerThread != 0 && value.OwnerThread != Environment.CurrentManagedThreadId)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (header.Frame != expected)
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                if (header.Context != context)
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                if (header.Stage != stage || header.PixelFormat != PixelFormat.Rgba32Float)
                {
                    return CompositeFrameStatus.UnsupportedStage;
                }
                // 借用中の準備済みグラフに触れる前に、対応する既存ソースの読取りを予約する。
                // 取得中は Update や終了処理がそのリースを返却できない。
                if (!frames.TryClaim(value.Source, expected, context, out claim, true))
                {
                    return CompositeFrameStatus.Busy;
                }

                if (!FrameBorrow.Matches(header, borrowed.Info))
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                if (!Open || !Matches(source, value))
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                root = borrowed.Retain() ?? throw new InvalidOperationException("Root Retain returned no reference.");
                if (ReferenceEquals(root, borrowed))
                {
                    root = null;
                    throw new InvalidOperationException("Root Retain must return an independent reference.");
                }
                // コールバックによるプロパティー取得の前に複製の所有権を受け取る。返却に失敗しても参照が残る。
                if (!FrameBorrow.Matches(header, borrowed.Info) || !FrameBorrow.Matches(header, root.Info))
                {
                    throw new InvalidOperationException("Root frame changed during Retain.");
                }

                if (!FrameBorrow.Matches(header, root.Info) || !Open || !Matches(source, value))
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                if (!queuedPresentation && RequireCompletedProducer is { } requireCompletedProducer)
                {
                    requireCompletedProducer(root);
                    if (!Open || !Matches(source, value))
                    {
                        return CompositeFrameStatus.StaleFrame;
                    }
                }
                claim!.AttachDraw(root, selectedItem: stage == FrameStage.ProcessedRgb);
                claim.MarkConsumerStarted();
                scope = new(info, root, claim, FrameAccessFactory);
                consumer(scope);
                var finalHeader = root.Info;
                if (!FrameBorrow.Matches(header, finalHeader) || !scope.IsCurrent)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                submission = new Submission(claim);
                accepted = true;
                return CompositeFrameStatus.Success;
            }
            catch (Exception error) { primary = error; throw; }
            finally
            {
                scope?.Close();
                var errors = new List<Exception>();
                if (root is not null)
                {
                    try
                    {
                        root.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); Failure(root, error); }
                }

                if (claim is not null && (!accepted || errors.Count != 0))
                {
                    try
                    {
                        if (claim.DrawAttachment is null)
                        {
                            claim.Rollback();
                        }
                        else
                        {
                            claim.Abort();
                        }
                    }
                    catch (Exception error) { errors.Add(error); Failure(claim, error); }
                }

                Exit();
                if (errors.Count != 0)
                {
                    submission = null;
                    if (primary is not null)
                    {
                        errors.Insert(0, primary);
                    }

                    throw new AggregateException("Composite read cleanup failed.", errors);
                }
            }
        }
        private sealed class ReadScope(CompositeFrameInfo info, IColorFrame input, FrameUpdateClaim claim, Func<ICompositeFrameReadScope, IPreviewFrameAccess>? factory) : ICompositeFrameNativeReadScope, IPreviewFrameAccess, IRgbFrameAccess
        {
            private readonly int ownerThread = Environment.CurrentManagedThreadId;
            private bool open = true;
            private IPreviewFrameAccess? access;
            public int? MaximumInputViews
            {
                get
                {
                    if (Environment.CurrentManagedThreadId != ownerThread)
                    {
                        throw new InvalidOperationException("preview-wrong-thread");
                    }

                    Check();
                    var maximum = factory is null ? null : (access ??= factory(this)).MaximumInputViews;
                    if (maximum is <= 0)
                    {
                        throw new InvalidOperationException("preview-invalid-view-limit");
                    }

                    return maximum;
                }
            }
            public bool TryAcquireFrame(RgbFrameRequest request, out IColorFrame? frame, out RgbFrameAcceptance? acceptance, out string reason)
            {
                frame = null;
                acceptance = null;
                reason = "rgb-frame-backend-unavailable";
                if (Environment.CurrentManagedThreadId != ownerThread)
                {
                    reason = "rgb-wrong-thread";
                    return false;
                }
                if (!IsCurrent)
                {
                    reason = "rgb-scope-closed";
                    return false;
                }
                return factory is not null && (access ??= factory(this)) is IRgbFrameAccess rgb && rgb.TryAcquireFrame(request, out frame, out acceptance, out reason);
            }
            public bool IsCurrent => open && claim.CanCommitNative;
            public FrameStamp Frame => claim.Frame;
            public ExecutionContextStamp Context => claim.Context;
            private void Check()
            {
                if (!IsCurrent)
                {
                    throw new ObjectDisposedException(nameof(ReadScope));
                }
            }
            public CompositeFrameInfo Info
            {
                get
                {
                    Check();
                    return info;
                }
            }
            public IColorFrame Input
            {
                get
                {
                    Check();
                    return input;
                }
            }
            public IFrameDrawRetirement NativeRetirement
            {
                get
                {
                    Check();
                    return claim.DrawAttachment?.Endpoint ?? throw new InvalidOperationException("Composite scope has no acquired native endpoint.");
                }
            }
            internal void Close()
            {
                open = false;
                if (access is IDisposable owned)
                {
                    owned.Dispose();
                }
            }
        }
        private sealed class Submission(FrameUpdateClaim claim) : ICompositeFrameSubmission, ICompositeFrameGpuUse
        {
            public ICompositeFrameGpuUse GpuUse => this;
            public CompositeFrameStatus EndDraw(bool submitted, bool succeeded) => claim.EndDraw(submitted, succeeded);
            public CompositeFrameStatus Abort()
            {
                if (claim.Read.Thread != Environment.CurrentManagedThreadId)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                claim.Abort();
                return CompositeFrameStatus.Cancelled;
            }
            public CompositeFrameStatus ReportCompleted(ExecutionContextStamp context) => claim.PollCompletion(context);
            public void ReportCompletionUnknown(CompositeFrameStatus reason)
            {
                if (claim.Read.Thread != Environment.CurrentManagedThreadId)
                {
                    throw new SynchronizationLockException("Composite submission belongs to its acquiring thread.");
                }

                claim.Abort();
            }
        }
        public void Dispose()
        {
            lock (gate)
            {
                closed = true;
                Complete();
            }
        }
    }
}
