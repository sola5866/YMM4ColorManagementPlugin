using YMM4ColorManagementPlugin.Integration.Composition.FrameOutput;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.Composition.Graphics;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Export.Execution;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Assignment;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Transforms.Execution;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.Integration.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition
{
    /// <summary>パイプラインの所有者を一組だけ生成し、SDK 経由で公開します。
    /// ネイティブ接続、コールバック終了、キュー完了の確認は組み立て時に受け取ります。</summary>
    internal sealed class HostComposition : IDisposable
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<HostComposition> retained = [];
        private static readonly ResourceMemoryBudget.State processMemory = new();
        internal ResourceMemoryBudget.Cpu CpuMemory { get; } = new(processMemory);
        // ネイティブ側のツールは、この合成オブジェクトが持つ設定やセッションを借りる。
        private static readonly object toolsGate = new();
        private static WeakReference<HostComposition>? toolsHost;
        internal static event Action? ToolAvailabilityChanged;
        internal static HostComposition? CurrentForTools
        {
            get
            {
                HostComposition? current;
                lock (toolsGate)
                {
                    if (toolsHost is null || !toolsHost.TryGetTarget(out current))
                    {
                        return null;
                    }
                }
                lock (current.gate)
                {
                    return current.published && !current.closing ? current : null;
                }
            }
        }
        private void PublishToTools()
        {
            lock (gate)
            {
                if (!published || closing)
                {
                    return;
                }

                lock (toolsGate)
                {
                    toolsHost = new(this);
                }
            }
            NotifyTools();
        }
        private void HideFromTools()
        {
            bool changed;
            lock (toolsGate)
            {
                changed = toolsHost is not null && toolsHost.TryGetTarget(out var value) && ReferenceEquals(value, this);
                if (changed)
                {
                    toolsHost = null;
                }
            }
            if (changed)
            {
                NotifyTools();
            }
        }
        private static void NotifyTools()
        {
            foreach (var observer in ToolAvailabilityChanged?.GetInvocationList() ?? [])
            {
                try
                {
                    ((Action)observer)();
                }
                catch (Exception error) { System.Diagnostics.Trace.WriteLine("Host tool notification failed: " + error); }
            }
        }
        private readonly object gate = new();
        private readonly ParticipantRegistry registry;
        private ParticipantRegistry.HostRegistration? publication;
        private IRegistration? analyticRegistration;
        private Func<Task>? closeNative, drainNativeUpdates;
        private readonly List<Task> nativeConnections = [];
        private readonly List<Exception> failures = [];
        private bool cleanupFailed;
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource rollbackCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource gpuClosure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool publishing, published, closing, cleanupStarted;
        internal long Generation
        {
            get;
        }
        internal ParticipantRegistry Registry => registry;
        internal bool FeatureAdmissionOpen
        {
            get
            {
                lock (gate)
                {
                    return published && !closing && publication?.IsCurrent == true;
                }
            }
        }
        internal HostObjectIdentityMap Identities
        {
            get;
        }
        internal ProjectColorPolicyStore Policies { get; } = new();
        internal ProjectColorPolicyRenderScope PolicyScopes
        {
            get;
        }
        internal Ymm4ProjectAdapter Projects
        {
            get;
        }
        internal SourceAssignmentOwner Assignments
        {
            get;
        }
        internal YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video.VideoInputSessionOwner VideoSessions { get; } = PipelineComposition.CreateVideoInputSessionOwner();
        internal FrameStateOwner Frames
        {
            get;
        }
        internal EffectProcessorSessionOwner Effects
        {
            get;
        }
        internal ITransformHost Transforms
        {
            get;
        }
        internal PreparedTransformSessionTerminalOwner TransformSessions { get; } = PipelineComposition.CreateTransformSessionTerminalOwner();
        internal ExportOperationCoordinator Exports
        {
            get;
        }
        internal IColorManagementHost? Api
        {
            get; private set;
        }
        internal Task Completion => completion.Task;
        // 後片付けが成功したことを示すタスク。Completion は借用の返却前に失敗を報告する場合がある。
        // 初期化時のエラーだけでは後片付けの失敗と見なさない。
        // 後片付けを確認するタスクが失敗した場合は資源を保持する。
        internal Task RollbackCompletion => rollbackCompletion.Task;
        internal YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video.VideoSourceCreationOwner? VideoCreations
        {
            get; private set;
        }
        internal NativeGraphicsContextRouter? Graphics
        {
            get;
        }
        internal YMM4ColorManagementPlugin.ColorPipeline.Preview.CompositeFramePresenter Presenter
        {
            get;
        }
        internal YMM4ColorManagementPlugin.ColorPipeline.Preview.CompositeFrameProvider? CompositeFrames
        {
            get;
        }
        internal StandardBgra8OutputConnection? StandardSdr
        {
            get;
        }
        internal PreDrawReaders PreDrawReaders { get; } = new();
        internal YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate.TimelineReprocessConnection Reprocess { get; }
        internal HostComposition(ParticipantRegistry registry) : this(registry, new NativeGraphicsContextRouter()) { }
        private HostComposition(ParticipantRegistry registry, NativeGraphicsContextRouter graphics) : this(registry, graphics, graphics)
        {
            Graphics = graphics;
            graphics.ConfigureCpuMemory(CpuMemory);
            Presenter.RequireCompletedProducer = root =>
            {
                if (root is YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership.DirectXTransformOutputLease native)
                {
                    native.CompleteQueuedRoot();
                }
            };
            Presenter.FrameAccessFactory = scope =>
            {
                if (!graphics.TryBorrowIssued(scope.Context, out var route, out var use))
                {
                    throw new InvalidOperationException("Composite context is unavailable.");
                }

                using var borrowed = use;
                return new DirectXCompositeFrameAccess(scope, route!.Identity, route.Context);
            };
            var nativeCapture = new NativeCompositeCaptureConnection(graphics, Presenter);
            CompositeFrames = PipelineComposition.CreateCompositeFrameProvider(Frames, Presenter, nativeCapture.Capture, cpuMemory: CpuMemory);
            StandardSdr = new(graphics, Presenter);
        }
        internal HostComposition(ParticipantRegistry registry, IFrameUpdateRetirementFactory update, IFrameDrawRetirementFactory draw)
        {
            Reprocess = new(playerClosing: PreDrawReaders.PlayerClosing);
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            Generation = checked(registry.CaptureSnapshot().HostGeneration + 1);
            Identities = new(Generation);
            PolicyScopes = new(Policies);
            Projects = new(Policies, Identities);
            Assignments = PipelineComposition.CreateSourceAssignmentOwner(Generation);
            Frames = PipelineComposition.CreateFrameStateOwner(update, draw);
            Effects = PipelineComposition.CreateEffectProcessorSessionOwner(Generation);
            Transforms = PipelineComposition.CreateTransformHost(registry);
            Exports = PipelineComposition.CreateExportOperationCoordinator(PolicyScopes);
            Presenter = PipelineComposition.CreateCompositeFramePresenter(Frames);
        }
        internal void Publish(bool noUntrackedProcessorCanExist, Func<HostComposition, HostEndpoints> createEndpoints, Action<HostComposition> connectNative, Func<Task> stopNative, bool scopedAdmission = false, bool connectReprocess = true,
            Func<Task>? drainUpdates = null, bool commonColorTransformsEnabled = true)
        {
            ArgumentNullException.ThrowIfNull(createEndpoints);
            ArgumentNullException.ThrowIfNull(connectNative);
            ArgumentNullException.ThrowIfNull(stopNative);
            lock (gate)
            {
                if (closing || published || publishing)
                {
                    throw new InvalidOperationException("Host composition is already active or closed.");
                }

                publishing = true;
                closeNative = stopNative;
                drainNativeUpdates = drainUpdates;
            }
            try
            {
                var endpoints = createEndpoints(this) ?? throw new InvalidOperationException("Native Host endpoints absent.");
                ArgumentNullException.ThrowIfNull(endpoints.Frames);
                ArgumentNullException.ThrowIfNull(endpoints.SourceStatus);
                ArgumentNullException.ThrowIfNull(endpoints.SourceRefresh);
                var api = new HostApiFacade(endpoints, commonColorTransformsEnabled ? Transforms : null, Effects, CpuMemory, luid => Graphics?.GetAdapterMemory(luid),
                    observation => { if (Graphics is { } graphics) { return graphics.AdmitAdapterMemory(observation); } observation.Dispose(); return null; });
                var pending = scopedAdmission ? registry.BeginScopedHostRegistration(api) : registry.BeginHostRegistration(api, noUntrackedProcessorCanExist);
                lock (gate)
                {
                    publication = pending;
                    Api = api;
                    VideoCreations = new(Generation, (IResourceMemoryHost)api);
                }
                if (connectReprocess)
                {
                    Reprocess.Install();
                    WatchNativeConnection(Reprocess.CpuClosure);
                }
                connectNative(this);
                lock (gate)
                {
                    if (closing)
                    {
                        throw new ObjectDisposedException(nameof(HostComposition));
                    }
                }

                if (commonColorTransformsEnabled)
                {
                    var participant = new AnalyticParticipant();
                    analyticRegistration = registry.Register(participant, participant.Descriptor.Identity);
                }
                if (!pending.Commit())
                {
                    throw new InvalidOperationException("Host publication became stale.");
                }

                if (registry.CaptureSnapshot().HostGeneration != Generation)
                {
                    throw new InvalidOperationException("Host generation differs from its issued identities.");
                }

                lock (gate)
                {
                    if (closing)
                    {
                        throw new ObjectDisposedException(nameof(HostComposition));
                    }

                    published = true;
                }
            }
            catch (Exception original) { lock (gate) { failures.Add(original); closing = true; } throw; }
            finally { lock (gate) { publishing = false; } StartCleanupIfReady(); }
            PublishToTools();
        }
        /// <summary>公開処理中に、導入した接続を一つずつ登録します。
        /// 各接続の CPU 側の終了を中核の終了条件に含め、予期せぬ切断があれば中核の受付を閉じます。</summary>
        internal void WatchNativeConnection(Task cpuClosure)
        {
            ArgumentNullException.ThrowIfNull(cpuClosure);
            lock (gate)
            {
                if (!publishing || closing || publication is null)
                {
                    throw new InvalidOperationException("Native connection observation belongs to active Host initialization.");
                }

                if (nativeConnections.Contains(cpuClosure))
                {
                    throw new InvalidOperationException("Native connection closure is already observed.");
                }

                nativeConnections.Add(cpuClosure);
            }
            _ = ObserveNativeConnectionAsync(cpuClosure);
        }
        private async Task ObserveNativeConnectionAsync(Task cpuClosure)
        {
            Exception[] causes;
            try
            {
                await cpuClosure.ConfigureAwait(false);
                causes = [new InvalidOperationException("Native connection closed while Host was active.")];
            }
            catch (Exception error) { causes = cpuClosure.Exception?.Flatten().InnerExceptions.ToArray() ?? [error]; }
            Exception[] errors;
            ParticipantRegistry.HostRegistration? registration;
            lock (gate)
            {
                if (closing)
                {
                    return; // 登録済みの終了タスクは、最後の後片付けでも独立して確認する。
                }

                closing = true;
                cleanupFailed = true;
                failures.AddRange(causes);
                errors = failures.ToArray();
                registration = publication;
            }
            HideFromTools();
            Run(Projects.StopEffectNotifications);
            // 公開処理中の Commit が監視側を呼び出している場合がある。
            // 新規受付を直ちに閉じ、実行中の呼び出しが終了してから所有者を破棄する。
            Run(() => registration?.Revoke(false));
            StartCleanupIfReady(); // 稼働中の接続障害を報告する前に中核を公開対象から外す。
            completion.TrySetException(new AggregateException("Host native connection ended unexpectedly.", errors));
        }
        internal Task BeginTerminal()
        {
            lock (gate)
            {
                closing = true;
            }

            HideFromTools();
            Run(Projects.StopEffectNotifications);
            StartCleanupIfReady();
            return Completion;
        }
        internal Task BeginVideoInputTerminal() => Task.WhenAll(VideoCreations?.Stop() ?? Task.CompletedTask, Exports.Retirement, gpuClosure.Task);
        private void StartCleanupIfReady()
        {
            lock (gate)
            {
                if (!closing || publishing || cleanupStarted)
                {
                    return;
                }

                cleanupStarted = true;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            _ = StopAdmissionsThenCleanup();
        }
        private async Task StopAdmissionsThenCleanup()
        {
            // 書き出しの新規受付を同期的に閉じ、ほかの公開受付は進行中の処理を待って閉じる。
            var committed = publication?.WasCommitted == true;
            var admittedExports = Exports.StopAdmission();
            // 受付済み Writer は Presenter、入力接続、プロジェクトと GPU を最後のフレームまで使う。
            await ObserveProofAsync(admittedExports).ConfigureAwait(false);
            Run(() => VideoCreations?.Stop());
            // 入力を受理したルート更新が、ソースを受け取って戻るまで現在の設定と接続を保持する。
            Task inputUpdateDrain = Task.CompletedTask;
            Run(() => inputUpdateDrain = drainNativeUpdates?.Invoke() ?? Task.CompletedTask);
            await ObserveProofAsync(inputUpdateDrain).ConfigureAwait(false);
            if (committed)
            {
                Run(() => publication?.Revoke(false));
            }
            // プロセス全体の新規受付を閉じ、各部品の進行中の処理を終了へ向かわせる。
            // キャッシュとソースの破棄はネイティブ側が担い、この中核のコールバック終了とは別に確認する。
            // 後続のデバイス終了処理が、各部品の終了タスクをまとめて待つ。
            Run(() => BeginVideoInputTerminal());
            Run(() => Graphics?.StopAdmission());
            Run(() => CompositeFrames?.Dispose());
            Run(Presenter.Dispose);
            Run(() => analyticRegistration?.Dispose());
            Run(Effects.Dispose);
            Task[] sources = [];
            Run(() => Frames.CloseAndCaptureSourceClosures(out sources));
            Task native = Task.CompletedTask, transforms = Task.CompletedTask, reprocess = Task.CompletedTask, video = Task.CompletedTask;
            Run(() => reprocess = Reprocess.Close());
            Run(() => native = closeNative is null ? Task.CompletedTask : closeNative.Invoke() ?? throw new InvalidOperationException("Native callback closure proof absent."));
            Run(() => transforms = TransformSessions.BeginTerminal());
            Run(() => video = VideoSessions.Close());
            Task[] connections;
            lock (gate)
            {
                connections = nativeConnections.ToArray();
            }

            _ = CompleteCleanupAsync(sources.Concat(connections).Concat(new[] { native, transforms, reprocess, video, VideoCreations?.CpuClosure ?? Task.CompletedTask, Exports.CpuClosure, Presenter.Completion, CompositeFrames?.Completion ?? Task.CompletedTask, committed ? publication!.CpuClosure : Task.CompletedTask }).ToArray(), committed);
        }
        private void Run(Action action)
        {
            try
            {
                action();
            }
            catch (Exception error) { RecordCleanupFailure(error); }
        }
        private void RecordCleanupFailure(Exception error)
        {
            Exception[] errors;
            lock (gate)
            {
                cleanupFailed = true;
                failures.Add(error);
                errors = failures.ToArray();
            }
            // 別のネイティブ終了タスクが未完了でも、判明した障害は報告できる。
            // 障害を報告した時点では、依存する所有者の資源をまだ解放できない。
            completion.TrySetException(new AggregateException("Host native and Pipeline closure failed.", errors));
            rollbackCompletion.TrySetException(new AggregateException("Host rollback could not be proven.", errors));
            gpuClosure.TrySetException(new AggregateException("Host GPU closure could not be proven.", errors));
        }
        private async Task ObserveProofAsync(Task proof)
        {
            try
            {
                await proof.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                foreach (var cause in proof.Exception?.Flatten().InnerExceptions.AsEnumerable() ?? new[] { error })
                {
                    RecordCleanupFailure(cause);
                }
            }
        }
        private async Task CompleteCleanupAsync(Task[] proofs, bool committed)
        {
            var all = Task.WhenAll(proofs.Select(ObserveProofAsync));
            // 終了を確認できない初期化は再開できない。Abort は登録を隠して再試行を拒否する。
            // ネイティブ処理の終了は別に確認する。
            if (!committed && completion.Task.IsFaulted)
            {
                Run(() => publication?.Abort(false));
            }

            await all.ConfigureAwait(false);
            // 最初の一覧を取得した後も、受付済みファクトリーが拒否結果の後片付けを登録することがある。
            // 全ネイティブ接続の CPU 受付を閉じた段階で、最後の CPU 終了一覧を取得する。
            await ObserveProofAsync(Exports.CpuClosure).ConfigureAwait(false);
            bool unsafeCleanup;
            lock (gate)
            {
                unsafeCleanup = cleanupFailed;
            }

            if (unsafeCleanup)
            {
                if (!committed)
                {
                    Run(() => publication?.Abort(false));
                }

                return; // このルートと依存する所有者をすべて強参照で保持する。
            }
            Run(PreDrawReaders.Close);
            Run(Assignments.Dispose);
            Run(Projects.Dispose);
            Run(Policies.Dispose);
            Exception[] errors;
            lock (gate)
            {
                errors = failures.ToArray();
            }

            if (errors.Length > 0)
            {
                completion.TrySetException(new AggregateException("Host native and Pipeline closure failed.", errors));
            }
            else
            {
                completion.TrySetResult();
            }

            lock (gate)
            {
                if (cleanupFailed)
                {
                    return;
                }
            }

            _ = CompleteGpuCleanupAsync(committed);
        }
        private async Task CompleteGpuCleanupAsync(bool committed)
        {
            // CPU 側の借用は戻った。ネイティブの経路資源と予算の所有者は、
            // 外部 Writer と動画ソース生成の両方が終了するまで保持する。
            try
            {
                var nativeUse = Task.WhenAll(Exports.Retirement, VideoCreations?.Completion ?? Task.CompletedTask);
                if (Graphics is not null)
                {
                    await Graphics.CloseAfter(nativeUse).ConfigureAwait(false);
                }
                else
                {
                    await nativeUse.ConfigureAwait(false);
                }

                CpuMemory.Dispose();
                if (!committed)
                {
                    Run(() => publication?.Abort(true));
                    await (publication?.CpuClosure ?? Task.CompletedTask).ConfigureAwait(false);
                }
                lock (gate)
                {
                    if (cleanupFailed)
                    {
                        return;
                    }
                }

                gpuClosure.TrySetResult();
                rollbackCompletion.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            catch (Exception error) { if (!committed) { Run(() => publication?.Abort(false)); } RecordCleanupFailure(error); gpuClosure.TrySetException(error); }
        }
        public void Dispose() => BeginTerminal();
        private sealed class AnalyticParticipant : ITransformParticipant
        {
            public ParticipantDescriptor Descriptor { get; } = new(new("analytic", PluginRole.Transform), PluginApiContract.CanonicalContractId, "1.0.0");
            public ITransformProvider Provider { get; } = new AnalyticTransformProvider();
        }
    }
}
