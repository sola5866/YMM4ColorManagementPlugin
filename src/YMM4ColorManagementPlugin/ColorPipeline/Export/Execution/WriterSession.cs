using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorModel.Compilation;

namespace YMM4ColorManagementPlugin.ColorPipeline.Export.Execution
{
    /// <summary>一回の書き出しで受信側、該当する発行結果、同期読取りを所有します。
    /// CPU 側の終了と、受信側の完全な終了確認を別々に扱います。</summary>
    internal sealed class WriterSession : IDisposable
    {
        private readonly object gate = new();
        private static readonly object retentionGate = new();
        private static readonly HashSet<WriterSession> retained = [];
        private readonly IColorManagedVideoFileWriter receiver;
        private readonly WriterParticipantTermination termination;
        private readonly Func<bool> isCurrent;
        private readonly Action<Action>? withCurrentProject;
        private readonly CancellationToken cancellation;
        private readonly CancellationToken inputCancellation;
        private readonly List<Exception> failures = [];
        private readonly List<IColorFrame> failedLeases = [];
        private readonly TaskCompletionSource cpuClosure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IColorFrame? publication;
        private ColorFrameInfo? publicationHeader;
        private VideoFileWriterFrame? facts;
        private ResourceStamp callback;
        private HostObjectId? boundRootSource;
        private long lastSequence = -1;
        private int readers, audioCalls;
        private bool attached, attaching, busy, closed, terminal, ownerReleased, observing;
        internal WriterSession(HostObjectId writer, ProjectColorOperationSnapshot frozen, IColorManagedVideoFileWriter receiver,
            VideoFileWriterColorContext context, Func<bool> isCurrent, CancellationToken cancellation, bool savesOnDispose = false,
            bool deferCancellationUntilDispose = false, bool useProjectOutput = false, Action<Action>? withCurrentProject = null)
        {
            WriterIdentity = writer;
            ProjectOwner = frozen.ProjectOwner ?? throw new ArgumentException("Missing frozen Project owner.");
            this.receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
            Context = context;
            this.isCurrent = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
            this.withCurrentProject = withCurrentProject;
            this.cancellation = cancellation;
            inputCancellation = deferCancellationUntilDispose ? CancellationToken.None : cancellation;
            ProjectOutputInput = useProjectOutput ? context.ProjectColor.OutputRgbColor
                ?? throw new ArgumentException("The project-output Writer requires resolved project output color.") : null;
            SavesOnDispose = savesOnDispose;
            termination = new(receiver, savesOnDispose);
            termination.Begin();
        }
        internal bool OwnsReceiver(object value) => ReferenceEquals(receiver, value);
        internal bool SavesOnDispose
        {
            get;
        }
        internal HostObjectId WriterIdentity
        {
            get;
        }
        internal ProjectOwnerHandle ProjectOwner
        {
            get;
        }
        internal VideoFileWriterColorContext Context
        {
            get;
        }
        internal RgbColorDescription? ProjectOutputInput
        {
            get;
        }
        internal long NextSequence
        {
            get
            {
                lock (gate)
                {
                    return checked(lastSequence + 1);
                }
            }
        }
        internal Task CpuClosure => cpuClosure.Task;
        internal Task Completion => completion.Task;
        private readonly TaskCompletionSource retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Retirement => retirement.Task;
        internal bool HasCleanupFailure
        {
            get
            {
                lock (gate)
                {
                    return failedLeases.Count != 0 || termination.HasCleanupFailure;
                }
            }
        }
        internal void Attach()
        {
            lock (gate)
            {
                if (attached || attaching || terminal)
                {
                    throw new InvalidOperationException("Writer already attached or closed.");
                }

                attaching = true;
            }
            RunWithCleanup(() => RunInput(() =>
            {
                termination.CaptureCompletion();
                RequireCurrent();
                termination.Attach(Context, inputCancellation);
                RequireCurrent();
                lock (gate)
                {
                    if (terminal)
                    {
                        throw new OperationCanceledException("Writer attachment closed.", cancellation);
                    }

                    attached = true;
                }
            }), () => { lock (gate) { attaching = false; } FinishTerminal(); });
        }
        private void RequireCurrent(bool checkCancellation = true)
        {
            if (checkCancellation)
            {
                inputCancellation.ThrowIfCancellationRequested();
            }
            if (!isCurrent())
            {
                inputCancellation.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Writer connection is stale.");
            }
        }
        private void RequireActive()
        {
            if (!attached || attaching || closed || terminal || failures.Count != 0)
            {
                // 同じフレームの音声が先に取消を受けて入力を閉じた場合も、
                // 映像側から同じ操作トークンを返して WaitAll の結果を保つ。
                inputCancellation.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Writer input is unavailable.");
            }
        }
        private void Validate(VideoFileWriterFrame frame, ColorFrameInfo h, HostObjectId expectedRootSource)
        {
            var input = ProjectOutputInput ?? Context.ProjectColor.WorkingColor;
            var stage = ProjectOutputInput is null ? FrameStage.WorkingRgb : FrameStage.RequestedRgb;
            if (frame.FrameIndex < 0 || frame.Sequence < 0 || !h.Frame.IsValid || h.Frame.Domain != ExecutionDomain.Export || h.Frame.UpdateSequence <= 0 ||
                !expectedRootSource.IsValid || expectedRootSource.HostGeneration != Context.ProjectColor.Project.HostGeneration || h.Frame.Root != expectedRootSource || h.Frame.Root.HostGeneration != Context.ProjectColor.Project.HostGeneration || h.Binding.HostGeneration != Context.ProjectColor.Project.HostGeneration ||
                h.Stage != stage || h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32 ||
                h.Transport != FrameStorageKind.MaterializedSurface || h.SurfaceFormat != SurfaceFormat.R32G32B32A32Float ||
                h.Storage.Width != Context.Width || h.Storage.Height != Context.Height || !h.IsPremultiplied ||
                !RgbFrameDescriptionResolver.HasSameFrozenColor(h.Color, input))
            {
                throw new InvalidOperationException("Writer RGB frame differs from its attachment.");
            }
        }
        internal void PublishFrame(ResourceStamp callbackResource, VideoFileWriterFrame frame, HostObjectId expectedRootSource)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(frame.Pixels);
            var header = frame.Pixels.Info;
            Validate(frame, header, expectedRootSource);
            RequireCurrent();
            if (!callbackResource.IsValid)
            {
                throw new ArgumentException("Invalid Writer callback resource.");
            }

            lock (gate)
            {
                RequireActive();
                if (boundRootSource is { } bound && bound != expectedRootSource)
                {
                    throw new InvalidOperationException("Writer root source changed.");
                }

                if (busy || readers != 0 || publication is not null || frame.Sequence != lastSequence + 1)
                {
                    throw new InvalidOperationException("Writer publication is busy or out of sequence.");
                }

                busy = true;
            }
            IColorFrame? held = null, previous = null;
            RunWithCleanup(() =>
            {
                held = frame.Pixels.Retain() ?? throw new InvalidOperationException("Writer Retain returned no independent reference.");
                if (ReferenceEquals(held, frame.Pixels))
                {
                    held = null;
                    throw new InvalidOperationException("Writer Retain returned the caller borrow.");
                }
                if (!FrameBorrow.Matches(header, frame.Pixels.Info))
                {
                    throw new InvalidOperationException("Writer caller frame changed during retention.");
                }

                Validate(frame, held.Info, expectedRootSource);
                if (!FrameBorrow.Matches(header, held.Info))
                {
                    throw new InvalidOperationException("Writer frame changed during retention.");
                }

                RequireCurrent();
                var final = held.Info;
                Validate(frame, final, expectedRootSource);
                RequireCurrent();
                if (!FrameBorrow.Matches(header, final))
                {
                    throw new InvalidOperationException("Writer frame changed during currentness check.");
                }

                lock (gate)
                {
                    RequireActive();
                    previous = publication;
                    boundRootSource = expectedRootSource;
                    publication = held;
                    held = null;
                    publicationHeader = final;
                    facts = frame;
                    callback = callbackResource;
                }
            }, () => RunWithCleanup(() => ReleaseAll(held, previous), () => { lock (gate) { busy = false; } FinishTerminal(); }));
        }
        internal void WriteVideo(ResourceStamp callbackResource, long expectedSequence,
            bool checkCancellationAfterCallback = true)
        {
            IColorFrame pixels;
            ColorFrameInfo header;
            VideoFileWriterFrame frame;
            HostObjectId rootSource;
            lock (gate)
            {
                RequireActive();
                if (busy || readers != 0 || publication is null || facts is null || callback != callbackResource || facts.Sequence != expectedSequence || expectedSequence != lastSequence + 1)
                {
                    throw new InvalidOperationException("Writer callback does not match its exact publication.");
                }

                busy = true;
                pixels = publication;
                header = publicationHeader!;
                frame = facts;
                rootSource = boundRootSource ?? throw new InvalidOperationException("Writer root source is absent.");
            }
            IColorFrame? reader = null;
            RunWithCleanup(() =>
            {
                try
                {
                    RequireCurrent();
                    var actual = pixels.Info;
                    Validate(frame, actual, rootSource);
                    if (!FrameBorrow.Matches(header, actual))
                    {
                        throw new InvalidOperationException("Writer publication changed before callback.");
                    }

                    lock (gate)
                    {
                        RequireActive();
                        publication = null;
                        facts = null;
                        lastSequence = expectedSequence;
                        readers++;
                        reader = new Reader(this, pixels, header);
                    }
                    termination.Invoke(() => receiver.WriteVideo(new(reader!, frame.FrameIndex, frame.Sequence)));
                    Validate(frame, pixels.Info, rootSource);
                    // コピー済みの画素はここで返す。型付き経路の取消は次の受付か、
                    // ネイティブ側のメディア処理が終わった後の CloseInput で検出する。
                    RequireCurrent(checkCancellationAfterCallback);
                    if (!FrameBorrow.Matches(header, pixels.Info))
                    {
                        throw new InvalidOperationException("Writer frame changed during callback.");
                    }
                }
                catch (Exception error) { try { Abort(error); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
            }, () => RunWithCleanup(() => reader?.Dispose(), () => { lock (gate) { busy = false; } FinishTerminal(); }));
        }
        internal void WriteAudio(float[] samples, Action<float[]> writeNativeAudio)
        {
            ArgumentNullException.ThrowIfNull(samples);
            ArgumentNullException.ThrowIfNull(writeNativeAudio);
            RequireCurrent();
            lock (gate)
            {
                RequireActive();
                audioCalls++;
            }
            RunWithCleanup(() => RunInput(() => { termination.Invoke(() => writeNativeAudio(samples)); RequireCurrent(); }),
                () => { lock (gate) { audioCalls--; } FinishTerminal(); });
        }
        internal void InputClosed()
        {
            IColorFrame? release;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                RequireActive();
                if (busy || readers != 0 || audioCalls != 0)
                {
                    throw new InvalidOperationException("Writer callbacks have not drained.");
                }

                closed = true;
                busy = true;
                release = publication;
                publication = null;
                facts = null;
            }
            RunWithCleanup(() => RunInput(() =>
            {
                ReleaseAll(release);
                // 最後のフレームの後に受け取り側が閉じた場合も、確定前に中止する。
                if (SavesOnDispose)
                {
                    WithCurrentOutputOwner(termination.InputClosed);
                }
                else
                {
                    cancellation.ThrowIfCancellationRequested();
                    RequireCurrent();
                    termination.InputClosed();
                }
            }), () => { lock (gate) { busy = false; if (SavesOnDispose) { terminal = true; } } FinishTerminal(); });
        }
        internal void FinalizeAndCommit()
        {
            lock (gate)
            {
                if (terminal)
                {
                    return;
                }

                if (!closed || busy || readers != 0 || audioCalls != 0)
                {
                    throw new InvalidOperationException("Writer input must drain before finalize.");
                }

                busy = true;
            }
            RunWithCleanup(() =>
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    RequireCurrent();
                    termination.FinalizeAndCommit(WithCurrentOutputOwner);
                }
                catch (Exception error) { Record(error); try { Abort(error); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
            }, () => { lock (gate) { terminal = true; busy = false; } FinishTerminal(); });
        }
        private void WithCurrentOutputOwner(Action accept)
        {
            void Accept()
            {
                cancellation.ThrowIfCancellationRequested();
                RequireCurrent();
                accept();
            }

            if (withCurrentProject is { } project)
            {
                project(Accept);
            }
            else
            {
                Accept();
            }
        }

        internal void Abort(Exception? error)
        {
            lock (gate)
            {
                if (terminal && !(SavesOnDispose && !cpuClosure.Task.IsCompleted))
                {
                    return;
                }

                terminal = true;
                closed = true;
            }
            try
            {
                termination.CaptureCompletion();
            }
            catch (Exception cleanup) { Record(cleanup); }
            RunWithCleanup(() => { try { termination.Abort(error); } catch (Exception cleanup) { Record(cleanup); throw; } }, FinishTerminal);
        }
        private void ReturnReader(IColorFrame pixels)
        {
            RunWithCleanup(() => ReleaseAll(pixels), () => { lock (gate) { readers--; } FinishTerminal(); });
        }
        private void ReleaseAll(params IColorFrame?[] values)
        {
            var errors = new List<Exception>();
            foreach (var value in values)
            {
                if (value is not null)
                {
                    try
                    {
                        value.Dispose();
                    }
                    catch (Exception error) { lock (gate) { failedLeases.Add(value); } Record(error); errors.Add(error); }
                }
            }

            if (errors.Count > 0)
            {
                throw new AggregateException("Writer pixel release failed.", errors);
            }
        }
        private void RunInput(Action action)
        {
            try
            {
                action();
            }
            catch (Exception error) { try { Abort(error); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
        }
        private static void RunWithCleanup(Action action, Action cleanup)
        {
            Exception? primary = null;
            try
            {
                action();
            }
            catch (Exception error) { primary = error; }
            try
            {
                cleanup();
            }
            catch (Exception error) { if (primary is not null) { throw new AggregateException(primary, error); } throw; }
            if (primary is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primary).Throw();
            }
        }
        private void Record(Exception error)
        {
            lock (gate)
            {
                if (!failures.Contains(error))
                {
                    failures.Add(error);
                }
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }
        }
        private void FinishTerminal()
        {
            IColorFrame? release;
            lock (gate)
            {
                if (!terminal || attaching || busy || readers != 0 || audioCalls != 0 || ownerReleased)
                {
                    return;
                }

                ownerReleased = true;
                release = publication;
                publication = null;
                facts = null;
            }
            var cleanup = new List<Exception>();
            try
            {
                ReleaseAll(release);
            }
            catch (Exception error) { Record(error); cleanup.Add(error); }
            try
            {
                termination.ReleaseOwner();
            }
            catch (Exception error) { Record(error); cleanup.Add(error); }
            lock (gate)
            {
                if (observing)
                {
                    return;
                }

                observing = true;
            }
            _ = Observe();
            if (cleanup.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanup[0]).Throw();
            }

            if (cleanup.Count > 1)
            {
                throw new AggregateException(cleanup);
            }
        }
        private async Task Observe()
        {
            try
            {
                await termination.CpuClosure.ConfigureAwait(false);
                lock (gate)
                {
                    if (failedLeases.Count != 0)
                    {
                        throw new AggregateException(failures);
                    }
                }
                cpuClosure.TrySetResult();
            }
            catch (Exception error) { Record(error); cpuClosure.TrySetException(error); }
            try
            {
                await termination.Completion.ConfigureAwait(false);
            }
            catch (Exception error) { Record(error); }
            try
            {
                await termination.Retirement.ConfigureAwait(false);
                await cpuClosure.Task.ConfigureAwait(false);
                retirement.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            catch (Exception error) { Record(error); retirement.TrySetException(error); }
            Exception[] errors;
            lock (gate)
            {
                errors = failures.ToArray();
            }

            if (errors.Length == 0)
            {
                completion.TrySetResult();
            }
            else
            {
                completion.TrySetException(new AggregateException("Writer completion failed.", errors));
            }
        }
        internal bool ReleaseCompletedCancellation(CancellationToken token)
        {
            bool Pure(Exception error) => error is OperationCanceledException c ? c.CancellationToken == token && c.InnerException is null :
                error is AggregateException a && a.InnerExceptions.Count > 0 && a.InnerExceptions.All(Pure);
            lock (gate)
            {
                if (!token.IsCancellationRequested || !completion.Task.IsCompleted || !cpuClosure.Task.IsCompletedSuccessfully || HasCleanupFailure || !failures.All(Pure))
                {
                    return false;
                }
            }
            if (!termination.ReleaseCompletedCancellation(token))
            {
                return false;
            }

            lock (retentionGate)
            {
                retained.Remove(this);
            }

            return true;
        }
        public void Dispose() => Abort(null);
        private sealed class Reader : IColorFrame, IFrameLeaseBorrowForwarder
        {
            private sealed class Owner(WriterSession session, IColorFrame pixels, ColorFrameInfo header)
            {
                internal readonly IColorFrame Pixels = pixels;
                internal readonly ColorFrameInfo Info = header;
                private int references = 1;
                internal void Retain()
                {
                    while (true)
                    {
                        var count = Volatile.Read(ref references);
                        if (count <= 0)
                        {
                            throw new ObjectDisposedException(nameof(Reader));
                        }

                        if (Interlocked.CompareExchange(ref references, checked(count + 1), count) == count)
                        {
                            return;
                        }
                    }
                }
                internal void Release()
                {
                    if (Interlocked.Decrement(ref references) == 0)
                    {
                        session.ReturnReader(Pixels);
                    }
                }
            }
            private Owner? owner;
            internal Reader(WriterSession session, IColorFrame pixels, ColorFrameInfo header)
            {
                owner = new(session, pixels, header);
            }
            private Reader(Owner owner)
            {
                this.owner = owner;
            }
            public ColorFrameInfo Info => (Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(Reader))).Info;
            public IColorFrame Retain()
            {
                var value = Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(Reader));
                value.Retain();
                return new Reader(value);
            }
            public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release();
            public void Borrow(Action<IColorFrame> callback)
            {
                ArgumentNullException.ThrowIfNull(callback);
                var value = Volatile.Read(ref owner) ?? throw new ObjectDisposedException(nameof(Reader));
                value.Retain();
                try
                {
                    if (!FrameBorrow.Matches(value.Info, value.Pixels.Info))
                    {
                        throw new InvalidOperationException("Writer reader changed.");
                    }

                    callback(value.Pixels);
                }
                finally { value.Release(); }
            }
        }
    }
}
