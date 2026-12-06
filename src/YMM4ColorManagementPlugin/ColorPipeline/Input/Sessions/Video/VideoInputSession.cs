using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi;

using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video
{
    internal sealed record VideoInputContent(VideoSourceColorInfo SourceColor, VideoFrameTiming Timing, VideoFrameGeometry Geometry);

    internal sealed record VideoInputPublication(ColorFrameInfo Frame, VideoInputContent Input,
        VideoInputResolutionSnapshot Resolution)
    {
        internal string PresentationKey => Resolution.Request.PresentationKey;
        internal SourceExecutionDomain ExecutionDomain => Resolution.Request.ExecutionDomain;
    }

    /// <summary>一つのソースの保留と発行を管理します。発行用のロックで、中核から見える出力の切替と不変の文脈をそろえます。
    /// 状態用のロック中は外部コードを実行しません。
    /// Completion は CPU 処理終了と、所有参照の解放または引き渡しを示します。GPU 完了は別途確認します。</summary>
    internal sealed partial class VideoInputSession : IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<VideoInputSession> retained = [];
        private readonly object gate = new(), publicationGate = new();
        private readonly ColorEncodingPlanCache sourcePlans = new();
        private readonly BindingStamp binding;
        private readonly VideoInputSourceSignal attached;
        private readonly Func<VideoInputResolutionSnapshot> resolution;
        private readonly Func<bool> bindingCurrent;
        private readonly Action disconnect;
        private readonly List<IColorFrame> graphRetained = [];
        private readonly List<object> failedResources = [];
        private readonly List<Exception> failures = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Transaction? pending;
        private IColorFrame? publishedLease;
        private IColorFrame? publishedProducer;
        private VideoInputPublication? publication;
        private VideoInputResolutionSnapshot? refresh;
        private long epoch = 1, lastSequence = -1;
        private int calls;
        private bool closed, faulted, publishing, disposalRequested, disposalStarted;
        internal Task Completion => completion.Task;
        internal VideoInputSession(HostObjectId source, string session, BindingStamp binding, VideoInputSourceSignal attached,
            Func<VideoInputResolutionSnapshot> resolution, Func<bool> bindingCurrent, Action disconnect)
        {
            if (!source.IsValid || !binding.IsValid || source.HostGeneration != binding.HostGeneration)
            {
                throw new ArgumentException("Invalid video session identity.");
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(session);
            SourceToken = source;
            SourceSessionKey = session;
            this.binding = binding;
            this.attached = attached ?? throw new ArgumentNullException(nameof(attached));
            this.resolution = resolution ?? throw new ArgumentNullException(nameof(resolution));
            this.bindingCurrent = bindingCurrent ?? throw new ArgumentNullException(nameof(bindingCurrent));
            this.disconnect = disconnect ?? throw new ArgumentNullException(nameof(disconnect));
        }
        public HostObjectId SourceToken
        {
            get;
        }
        public string SourceSessionKey
        {
            get;
        }
        private long Enter()
        {
            lock (gate)
            {
                if (closed || faulted)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                calls++;
                return epoch;
            }
        }
        private bool EnterTerminalCall()
        {
            lock (gate)
            {
                if (disposalStarted)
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
            }

            FinishDisposal();
        }
        // ネイティブ受信側の Attach から、ソースや中核の終了処理へ同期的に再入することがある。
        // 接続解除は Attach の結果を待つ。待機用に入力 Update を発行しない。
        internal IDisposable BeginAttachmentCall()
        {
            _ = Enter();
            return new AttachmentCall(this);
        }
        private sealed class AttachmentCall(VideoInputSession owner) : IDisposable
        {
            private int closed; public void Dispose()
            {
                if (Interlocked.Exchange(ref closed, 1) == 0)
                {
                    owner.Exit();
                }
            }
        }
        private void RequireEpoch(long expected)
        {
            lock (gate)
            {
                if (closed || faulted || epoch != expected)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }
            }
        }
        private VideoInputResolutionSnapshot Observe(long expected)
        {
            var snapshot = resolution();
            var current = bindingCurrent();
            RequireEpoch(expected);
            if (!current || snapshot?.Request is null || string.IsNullOrWhiteSpace(snapshot.SnapshotId) || snapshot.Request.SourceSessionToken != SourceSessionKey)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            return snapshot;
        }
        public VideoInputResolutionSnapshot CaptureResolutionSnapshot()
        {
            var generation = Enter();
            return Finish(() => Observe(generation), Exit);
        }
        private static T Finish<T>(Func<T> operation, params Action[] cleanup)
        {
            T result = default!;
            var errors = new List<Exception>();
            try
            {
                result = operation();
            }
            catch (Exception error) { errors.Add(error); }
            foreach (var close in cleanup)
            {
                try
                {
                    close();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors.Count > 1)
            {
                throw new AggregateException(errors);
            }

            return result;
        }
        internal VideoInputPublication? ReadPublication()
        {
            lock (publicationGate)
                lock (gate)
                {
                    return closed || faulted || publishing ? null : publication;
                }
        }
        // メタデータと独立して保持した出力を組にして受け入れる。
        // この読み取りは完了済みのソース Update が持っていた権限を引き継がない。
        // ネイティブ資源の有効性と、生成側・利用側の GPU 完了はこの読み取りから判断しない。
        internal PublicationRead AcquirePublication(VideoInputPublication expected)
        {
            ArgumentNullException.ThrowIfNull(expected);
            var generation = Enter();
            IColorFrame? owned = null;
            IFrameReadTicket? ticket = null;
            PublicationRead? accepted = null;
            var errors = new List<Exception>();
            try
            {
                lock (publicationGate)
                {
                    RequirePublication(expected, generation);
                    IColorFrame borrowed;
                    lock (gate)
                    {
                        borrowed = publishedLease ?? throw new VideoInputResolutionSnapshotStaleException();
                    }

                    owned = FrameBorrow.RetainExact(borrowed);
                    if (!FrameBorrow.Matches(expected.Frame, owned.Info))
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    if (owned is ITransformOutputLease transform &&
                        (transform.Use is not IFrameUseOwner use || !use.TryBeginRead(expected.Frame.Frame, expected.Frame.Context, out ticket)))
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    RequirePublication(expected, generation);
                    accepted = new(this, expected, owned, ticket, generation);
                    owned = null;
                    ticket = null;
                }
            }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count == 0)
            {
                try
                {
                    accepted!.RequireCurrent();
                    return accepted;
                }
                catch (Exception error) { errors.Add(error); }
            }

            try
            {
                accepted?.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                ticket?.Dispose();
            }
            catch (Exception error)
            {
                errors.Add(error);
                lock (gate)
                {
                    failedResources.Add(ticket!);
                    failures.Add(error);
                }
                lock (retentionGate)
                {
                    retained.Add(this);
                }
            }
            try
            {
                if (owned is not null)
                {
                    ReleaseAll(owned);
                }
            }
            catch (Exception error) { errors.Add(error); }
            if (accepted is null)
            {
                try
                {
                    Exit();
                }
                catch (Exception error) { errors.Add(error); }
            }

            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            throw new AggregateException("Video publication acquisition and return failed.", errors);
        }
        private void RequirePublication(VideoInputPublication expected, long generation)
        {
            var observed = Observe(generation);
            var request = observed.Request;
            lock (gate)
            {
                if (closed || faulted || publishing || epoch != generation || !ReferenceEquals(publication, expected) || publishedLease is null)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }
            }

            if (request.SourceSessionToken != SourceSessionKey || request.PresentationKey != expected.PresentationKey || request.ExecutionDomain != expected.ExecutionDomain)
            {
                throw new VideoInputResolutionSnapshotStaleException();
            }

            var exact = Matches(observed, expected.Resolution);
            lock (gate)
            {
                if (!exact && (request.ExecutionDomain != SourceExecutionDomain.Preview || refresh is null || !Matches(refresh, observed)))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }
            }

            RequireEpoch(generation);
        }
        internal sealed class PublicationRead(VideoInputSession owner, VideoInputPublication publication, IColorFrame owned, IFrameReadTicket? ticket, long epoch) : IDisposable
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private IColorFrame? held = owned;
            internal VideoInputPublication Publication { get; } = publication;
            internal IColorFrame Output
            {
                get
                {
                    RequireCurrent();
                    return held!;
                }
            }
            internal IFrameReadTicket ReadTicket
            {
                get
                {
                    RequireCurrent();
                    return ticket ?? throw new InvalidOperationException("Native publication requires its published frame-use ticket.");
                }
            }
            internal void RequireCurrent()
            {
                if (thread != Environment.CurrentManagedThreadId || Volatile.Read(ref held) is not { } output)
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                owner.RequirePublication(Publication, epoch);
                if (!FrameBorrow.Matches(Publication.Frame, output.Info))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                if (ticket is not null && (output is not ITransformOutputLease transform || transform.Use is not IFrameUseOwner use || !use.IsReadTicketOpen(ticket)))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                owner.RequirePublication(Publication, epoch);
            }
            public void Dispose()
            {
                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Publication read must return on its issuing thread.");
                }

                var output = Interlocked.Exchange(ref held, null);
                if (output is null)
                {
                    return;
                }

                var errors = new List<Exception>();
                try
                {
                    ticket?.Dispose();
                }
                catch (Exception error)
                {
                    errors.Add(error);
                    lock (owner.gate)
                    {
                        owner.failedResources.Add(ticket!);
                        owner.failures.Add(error);
                    }
                    lock (retentionGate)
                    {
                        retained.Add(owner);
                    }
                }
                try
                {
                    owner.ReleaseAll(output);
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    owner.Exit();
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException("Video publication read return failed.", errors);
                }
            }
        }
        internal void RequestRefresh()
        {
            var generation = Enter();
            Finish(() => { var next = Observe(generation); lock (gate) { if (!closed && epoch == generation) { refresh = next; } } return true; }, Exit);
        }
        internal IVideoInputFrameTransaction PrepareFrame(DecodedVideoFrame decoded)
        {
            ArgumentNullException.ThrowIfNull(decoded);
            var producerFrame = decoded.Pixels;
            long generation;
            try
            {
                generation = Enter();
            }
            catch (VideoInputResolutionSnapshotStaleException) { return new Rejected(VideoInputCommitResult.RejectedStale); }
            IColorFrame? owned = null;
            return Finish<IVideoInputFrameTransaction>(() =>
            {
                try
                {
                    var snapshot = Observe(generation);
                    var header = decoded.CapturedInfo;
                    SourceUpdate? update;
                    lock (gate)
                    {
                        update = sourceUpdate;
                    }

                    if (update is null)
                    {
                        return new Rejected(VideoInputCommitResult.RejectedStale);
                    }

                    decoded.RequireCurrent(update.Context);
                    RequireIssuedUpdate(header, snapshot, update);
                    // Create で同じ更新・入力指定のタグと復号後の RGB を照合済み。
                    // 外部実装の定義ビューは内部で変化し得るため、採用前に色定義を再確認する。
                    if (header.Color.Definitions is not ColorDefinitionView && !ValidateAcceptedColor(header, decoded.SourceColor, snapshot))
                    {
                        return new Rejected(VideoInputCommitResult.RejectedContract);
                    }

                    var content = new VideoInputContent(decoded.SourceColor, decoded.Timing, decoded.Geometry);
                    owned = FrameBorrow.RetainExact(producerFrame);
                    if (!FrameBorrow.Matches(header, owned.Info))
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    var latest = Observe(generation);
                    RequireIssuedUpdate(header, latest, update);
                    if (!Matches(snapshot, latest))
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    if (!FrameBorrow.Matches(header, owned.Info))
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    lock (gate)
                    {
                        if (closed || faulted || epoch != generation || !ReferenceEquals(sourceUpdate, update) ||
                            pending is not null || header.Frame.UpdateSequence <= lastSequence)
                        {
                            return new Rejected(VideoInputCommitResult.RejectedStale);
                        }

                        if (publication is { } previous && previous.PresentationKey != snapshot.Request.PresentationKey)
                        {
                            refresh = null;
                            publication = null;
                            if (publishedLease is not null)
                            {
                                graphRetained.Add(publishedLease);
                                publishedLease = null;
                            }
                            if (publishedProducer is not null)
                            {
                                graphRetained.Add(publishedProducer);
                                publishedProducer = null;
                            }
                        }
                        pending = new(this, owned, header, content, snapshot, generation, update);
                        owned = null;
                        return pending;
                    }
                }
                catch (VideoInputResolutionSnapshotStaleException) { return new Rejected(VideoInputCommitResult.RejectedStale); }
            }, () => { if (owned is not null) { ReleaseAll(owned); } }, Exit);
        }
        private bool ValidateAcceptedColor(ColorFrameInfo frame, VideoSourceColorInfo source, VideoInputResolutionSnapshot snapshot)
        {
            lock (sourcePlans)
            {
                return SourceRgbDescriptionResolver.MatchesAcceptedVideoColor(frame, source, snapshot.Request, attached, sourcePlans);
            }
        }
        private static bool Matches(VideoInputResolutionSnapshot a, VideoInputResolutionSnapshot b) => ReferenceEquals(a, b) || a.SnapshotId == b.SnapshotId &&
            a.Request.HasSameAssignment(b.Request) &&
            a.Request.SourceSessionToken == b.Request.SourceSessionToken && a.Request.PresentationKey == b.Request.PresentationKey && a.Request.ExecutionDomain == b.Request.ExecutionDomain;
        private void RequirePending(Transaction transaction, VideoInputResolutionSnapshot observed)
        {
            RequireIssuedUpdate(transaction.Frame!, observed, transaction.SourceUpdate);
            lock (gate)
            {
                if (closed || faulted || epoch != transaction.Epoch || !ReferenceEquals(pending, transaction) ||
                    transaction.Frame!.Frame.UpdateSequence <= lastSequence || !Matches(transaction.Snapshot, observed))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }
            }
        }
        private void Commit(Transaction transaction, IColorFrame output, Action connect, Action rollback)
        {
            var generation = Enter();
            IColorFrame? candidate = null;
            var release = new List<IColorFrame>();
            Exception? primary = null;
            try
            {
                var observed = Observe(generation);
                RequirePending(transaction, observed);
                var header = output.Info;
                var input = transaction.Frame!;
                var sameColor = header.Stage == FrameStage.SourceRgb && header.PixelFormat == PixelFormat.Rgba32Float
                    && header.Precision == DrawPrecision.Float32 && header.Encoding == input.Encoding
                    && header.PixelEncoding.Equals(input.PixelEncoding) && header.RgbSemantics == input.RgbSemantics
                    && ReferenceEquals(header.ColorOrNull, input.ColorOrNull);
                if (header.Frame != input.Frame || header.Binding != binding || header.Context != input.Context || !sameColor)
                {
                    throw new InvalidOperationException("Video output must preserve the exact Source RGB representation.");
                }

                candidate = FrameBorrow.RetainExact(output);
                if (!FrameBorrow.Matches(header, candidate.Info))
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                lock (publicationGate)
                {
                    RequirePending(transaction, Observe(generation));
                    if (!FrameBorrow.Matches(header, candidate.Info))
                    {
                        throw new VideoInputResolutionSnapshotStaleException();
                    }

                    lock (gate)
                    {
                        publishing = true;
                    }

                    var attempted = false;
                    try
                    {
                        attempted = true;
                        connect();
                        RequirePending(transaction, Observe(generation));
                        var final = candidate.Info;
                        if (!FrameBorrow.Matches(header, final))
                        {
                            throw new VideoInputResolutionSnapshotStaleException();
                        }

                        if (candidate is ITransformOutputLease transform)
                        {
                            if (transform.Use is not IFrameUseOwner use || use.Frame != header.Frame || use.Context != header.Context)
                            {
                                throw new InvalidOperationException("Video publication requires its exact Pipeline frame-use owner.");
                            }

                            use.Publish();
                        }
                        lock (gate)
                        {
                            if (closed || faulted || epoch != generation || !ReferenceEquals(pending, transaction))
                            {
                                throw new VideoInputResolutionSnapshotStaleException();
                            }

                            if (publishedLease is not null)
                            {
                                release.Add(publishedLease);
                            }

                            if (publishedProducer is not null)
                            {
                                release.Add(publishedProducer);
                            }

                            release.AddRange(graphRetained);
                            graphRetained.Clear();
                            publishedLease = candidate;
                            candidate = null;
                            publishedProducer = transaction.TakeProducer() ?? throw new InvalidOperationException("Producer reference already consumed.");
                            publication = new(final, transaction.Content, transaction.Snapshot);
                            lastSequence = input.Frame.UpdateSequence;
                            pending = null;
                            refresh = null;
                        }
                    }
                    catch (Exception error)
                    {
                        if (attempted)
                        {
                            try
                            {
                                rollback();
                            }
                            catch (Exception rollbackFailure)
                            {
                                lock (gate)
                                {
                                    faulted = true;
                                    epoch++;
                                    publication = null;
                                    refresh = null;
                                    pending = null;
                                    if (publishedLease is not null)
                                    {
                                        graphRetained.Add(publishedLease);
                                        publishedLease = null;
                                    }
                                    if (publishedProducer is not null)
                                    {
                                        graphRetained.Add(publishedProducer);
                                        publishedProducer = null;
                                    }
                                    if (candidate is not null)
                                    {
                                        graphRetained.Add(candidate);
                                        candidate = null;
                                    }
                                    var inputHold = transaction.TakeProducer();
                                    if (inputHold is not null)
                                    {
                                        graphRetained.Add(inputHold);
                                    }
                                }
                                throw new AggregateException(error, rollbackFailure);
                            }
                        }
                        throw;
                    }
                    finally
                    {
                        lock (gate)
                        {
                            publishing = false;
                        }
                    }
                }
            }
            catch (Exception error) { primary = error; }
            finally
            {
                if (candidate is not null)
                {
                    release.Add(candidate);
                }

                try
                {
                    ReleaseAll(release.ToArray());
                }
                catch (Exception error) { primary = Combine(primary, error); }
                try
                {
                    Exit();
                }
                catch (Exception error) { primary = Combine(primary, error); }
            }
            if (primary is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            }
        }
        private static Exception Combine(Exception? primary, Exception cleanup) => primary is null ? cleanup : new AggregateException(primary, cleanup);
        private void Abort(Transaction transaction, string reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            lock (gate)
            {
                if (!ReferenceEquals(pending, transaction))
                {
                    return;
                }

                pending = null;
                var preserve = publication is not null && refresh is not null && publication.PresentationKey == refresh.Request.PresentationKey
                    && publication.PresentationKey == transaction.Snapshot.Request.PresentationKey;
                if (!preserve)
                {
                    publication = null;
                    if (publishedLease is not null)
                    {
                        graphRetained.Add(publishedLease);
                        publishedLease = null;
                    }
                    if (publishedProducer is not null)
                    {
                        graphRetained.Add(publishedProducer);
                        publishedProducer = null;
                    }
                }
                refresh = null;
            }
        }
        public bool CanRetainPreviewPublication(string sourceSessionToken, string presentationKey)
        {
            long generation;
            try
            {
                generation = Enter();
            }
            catch (VideoInputResolutionSnapshotStaleException) { return false; }
            return Finish(() =>
            {
                try
                {
                    var current = Observe(generation);
                    lock (gate)
                    {
                        return !closed && !faulted && !publishing && sourceSessionToken == SourceSessionKey &&
                        current.Request.ExecutionDomain == SourceExecutionDomain.Preview && current.Request.PresentationKey == presentationKey && publication?.PresentationKey == presentationKey;
                    }
                }
                catch (VideoInputResolutionSnapshotStaleException) { return false; }
            }, Exit);
        }
        public void Invalidate(string reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            Transaction? aborted;
            lock (gate)
            {
                epoch++;
                refresh = null;
                publication = null;
                aborted = pending;
                if (!publishing)
                {
                    pending = null;
                }

                if (publishedLease is not null)
                {
                    graphRetained.Add(publishedLease);
                    publishedLease = null;
                }
                if (publishedProducer is not null)
                {
                    graphRetained.Add(publishedProducer);
                    publishedProducer = null;
                }
            }
            if (aborted is not null && !IsPublishing())
            {
                aborted.Abort(reason);
            }
        }
        private bool IsPublishing()
        {
            lock (gate)
            {
                return publishing;
            }
        }
        public void BeginSourceTeardown(string reason)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
            lock (gate)
            {
                closed = true;
            }

            Invalidate(reason);
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (disposalRequested)
                {
                    return;
                }

                disposalRequested = true;
                closed = true;
                epoch++;
            }
            FinishDisposal();
        }
        private void FinishDisposal()
        {
            Transaction? aborted;
            IColorFrame[] release;
            lock (gate)
            {
                if (!disposalRequested || disposalStarted || calls != 0 || publishing)
                {
                    return;
                }

                disposalStarted = true;
                aborted = pending;
                pending = null;
                publication = null;
                var all = new List<IColorFrame>(graphRetained);
                graphRetained.Clear();
                if (publishedLease is not null)
                {
                    all.Add(publishedLease);
                }

                publishedLease = null;
                if (publishedProducer is not null)
                {
                    all.Add(publishedProducer);
                }

                publishedProducer = null;
                release = all.ToArray();
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            var errors = new List<Exception>();
            lock (sourcePlans)
            {
                sourcePlans.Clear();
            }

            try
            {
                disconnect();
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    failedResources.AddRange(release);
                    if (aborted is not null)
                    {
                        failedResources.Add(aborted);
                    }

                    failures.Add(error);
                }
                completion.TrySetException(error);
                throw;
            }
            try
            {
                aborted?.CloseAfterDisconnect();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                ReleaseAll(release);
            }
            catch (Exception error) { errors.Add(error); }
            lock (gate)
            {
                errors.AddRange(failures);
            }

            if (errors.Count == 0)
            {
                completion.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            else
            {
                var error = new AggregateException("Video source cleanup failed.", errors);
                completion.TrySetException(error);
                throw error;
            }
        }
        private void ReleaseAll(params IColorFrame[] leases)
        {
            var errors = new List<Exception>();
            foreach (var lease in leases)
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception error)
                {
                    errors.Add(error);
                    lock (gate)
                    {
                        failedResources.Add(lease);
                        failures.Add(error);
                    }
                    lock (retentionGate)
                    {
                        retained.Add(this);
                    }
                }
            }

            if (errors.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
            }

            if (errors.Count > 1)
            {
                throw new AggregateException(errors);
            }
        }
        private sealed class Transaction(VideoInputSession owner, IColorFrame producer, ColorFrameInfo frame,
            VideoInputContent content, VideoInputResolutionSnapshot snapshot, long epoch, SourceUpdate? sourceUpdate) : IVideoInputFrameTransaction
        {
            private IColorFrame? held = producer; private int terminal;
            internal readonly long Epoch = epoch; internal readonly VideoInputContent Content = content; internal readonly VideoInputResolutionSnapshot Snapshot = snapshot;
            internal readonly SourceUpdate? SourceUpdate = sourceUpdate;
            public VideoInputCommitResult Result => VideoInputCommitResult.AppliedCanonical;
            public ColorFrameInfo? Frame { get; } = frame;
            internal IColorFrame? TakeProducer() => Interlocked.Exchange(ref held, null);
            public void CommitOutputAtomic(IColorFrame output, Action connectOutput, Action rollbackOutput)
            {
                ArgumentNullException.ThrowIfNull(output);
                ArgumentNullException.ThrowIfNull(connectOutput);
                ArgumentNullException.ThrowIfNull(rollbackOutput);
                if (!owner.EnterTerminalCall())
                {
                    throw new VideoInputResolutionSnapshotStaleException();
                }

                Exception? primary = null;
                try
                {
                    if (Interlocked.CompareExchange(ref terminal, 1, 0) != 0)
                    {
                        throw new InvalidOperationException("Video transaction is terminal.");
                    }

                    try
                    {
                        owner.Commit(this, output, connectOutput, rollbackOutput);
                    }
                    catch (Exception error) { primary = error; }
                    try
                    {
                        owner.Abort(this, "frame-commit-failed");
                    }
                    catch (Exception error) { primary = Combine(primary, error); }
                    var remaining = TakeProducer();
                    try
                    {
                        if (remaining is not null)
                        {
                            owner.ReleaseAll(remaining);
                        }
                    }
                    catch (Exception error) { primary = Combine(primary, error); }
                }
                catch (Exception error) { primary = Combine(primary, error); }
                finally { try { owner.Exit(); } catch (Exception error) { primary = Combine(primary, error); } }
                if (primary is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
                }
            }
            public void Abort(string reason)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(reason);
                if (!owner.EnterTerminalCall())
                {
                    return;
                }

                Exception? primary = null;
                try
                {
                    if (Interlocked.CompareExchange(ref terminal, 1, 0) == 0)
                    {
                        try
                        {
                            owner.Abort(this, reason);
                        }
                        catch (Exception error) { primary = error; }
                        var release = TakeProducer();
                        try
                        {
                            if (release is not null)
                            {
                                owner.ReleaseAll(release);
                            }
                        }
                        catch (Exception error) { primary = Combine(primary, error); }
                    }
                }
                finally { try { owner.Exit(); } catch (Exception error) { primary = Combine(primary, error); } }
                if (primary is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
                }
            }
            internal void CloseAfterDisconnect()
            {
                Interlocked.Exchange(ref terminal, 1);
                var release = TakeProducer();
                if (release is not null)
                {
                    owner.ReleaseAll(release);
                }
            }
            public void Dispose() => Abort("transaction-disposed");
        }
        private sealed class Rejected(VideoInputCommitResult result) : IVideoInputFrameTransaction
        {
            public VideoInputCommitResult Result => result; public ColorFrameInfo? Frame => null;
            public void CommitOutputAtomic(IColorFrame output, Action connectOutput, Action rollbackOutput) => throw new InvalidOperationException("Rejected video transaction.");
            public void Abort(string reason)
            {
            }
            public void Dispose()
            {
            }
        }
    }
}
