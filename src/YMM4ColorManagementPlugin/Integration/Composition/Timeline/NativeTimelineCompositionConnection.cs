using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Background;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.Integration.Sources.FileReads;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Reflection;
using Vortice.Direct2D1;
using PublicGraphEffectProcessor = YMM4ColorManagementPlugin.Rendering.DirectX.IColorVideoEffectProcessor;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    /// <summary>標準の生成素材と背景を取り込み、完了したルートを発行します。
    /// ネイティブコールバックと、その呼び出しに限って使う変換スロットを所有します。
    /// フレームはパイプライン、各スロットのキュー完了は描画層が管理します。</summary>
    internal sealed partial class NativeTimelineCompositionConnection : IDisposable
    {
        private static readonly PropertyInfo output = TimelineRootUpdateConnection.ResolveTargets().Update.DeclaringType!.GetProperty("Output")!;
        private static readonly object retentionGate = new(); private static readonly HashSet<NativeTimelineCompositionConnection> retained = [];
        private readonly HostComposition host;
        internal Action<DirectXTransformOutputLease, ID2D1Image, ID2D1DeviceContext>? BeforeTransitionEffectsForTests;
        private readonly NativeTimelineRootScopeConnection correspondence;
        private readonly NativeRootAdmission admission;
        private readonly EffectFactoryConnection factories;
        private readonly NativePrefetchPreparationConnection prefetch;
        private readonly TimelineRootUpdateConnection roots;
        private readonly TimelineItemUpdateConnection items;
        private readonly EffectedSourceInputConnection inputs;
        private readonly TimelineBackgroundConnection background;
        private readonly StockBitmapProvenance bitmapProvenance = new();
        internal FileSourceAccess FileReads
        {
            get;
        }
        private readonly StockWicBitmapConnection wic;
        private readonly StockLeafUpdateConnection leaves;
        internal BrushCompositionConnection Brushes
        {
            get;
        }
        private readonly SelectedItemReadConnection selectedItemReads;
        private readonly SceneCompositionConnection scenes;
        private readonly SceneCompositionConnection composites;
        private readonly TransitionCompositionConnection transitions;
        private readonly FrameBufferInputConnection frameBuffers;
        private readonly VideoSourceFactoryConnection videoFactories;
        internal NativeVideoInputConnection Video
        {
            get;
        }
        internal NativeImageInputConnection Image
        {
            get;
        }
        private readonly object gate = new(); private readonly HashSet<Task> retirements = [];
        // ネイティブの生成処理が、戻った処理器を所有者がすべて登録する前に失敗することがある。
        // ここでは後片付けだけを引き受け、セッション表はパイプラインに一元化する。
        private readonly HashSet<OrdinaryEffectProcessorAdapter> processors = [];
        private readonly HashSet<IVideoEffectProcessor> processorReservations = new(ReferenceEqualityComparer.Instance);
        private readonly List<Exception> failures = [];
        private readonly List<DirectXColorEncodingFrameFactory> failedSlots = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool installed, closing, closeStarted;
        private long fanRgbRevision;
        internal Task CpuClosure => completion.Task;
        internal NativeTimelineCompositionConnection(HostComposition host, Func<object, bool> requestUpdate, bool fileReadsEnabled = true)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.fileReadsEnabled = fileReadsEnabled;
            FileReads = new(host, bitmapProvenance, TryEnterFileRead, ExitFileRead);
            Brushes = new(FanDrawingTarget, ReadSceneBrush, FileReads, PrepareFileBrush, HoldFileBrush, () => current.Value is not null,
                () => current.Value?.Scope.Context,
                input => RequireCall().HoldBrushInput(input))
            {
                PrepareStandardFileImage = PrepareStandardFileBrush
            };
            selectedItemReads = new(UpdateSelectedItem, BeginSelectedStandardUpdate, CloseSelectedItem, SourceDisposed);
            UpdatedTimelineReads = new(host, FindUpdatedTimelineSource, TryGetCanvas,
                IsolateRootEvaluation, HasQueueOrderedGraph);
            Image = new(host, bitmapProvenance, Track);
            bitmapProvenance.OriginalRetired = Image.RetireBitmap;
            this.requestUpdate = requestUpdate ?? throw new ArgumentNullException(nameof(requestUpdate));
            var graphics = host.Graphics ?? throw new ArgumentException("Native graphics composition required.", nameof(host));
            correspondence = new(host.Frames, new FrameExecutionScope(host.Frames), host.PolicyScopes, host.Projects, host.Identities,
                (root, native) => graphics.Observe(root, native.DeviceContext).Identity, PublishRoot);
            correspondence.RootFrameRetired = ReleaseClosedItemGraphs;
            correspondence.ItemRetiring = source => RetireStaticEffectSnapshotsForSource(source.Source);
            correspondence.RequiresGraphRetirement = HasRetainedRootEvaluation;
            factories = new((effect, devices, raw) =>
            {
                if (correspondence.Current is null)
                {
                    return raw;
                }

                var factoryCall = RequireCall();
                var alreadyManaged = raw is PublicGraphEffectProcessor;
                var nestedFactory = EffectFactoryConnection.IsNestedFactory;
                var delegatedUpdate = factoryCall.Ordinary?.CallingNative == true;
                if (nestedFactory || delegatedUpdate)
                {
                    if (alreadyManaged)
                    {
                        throw new NotSupportedException("Delegated managed effects require a managed child boundary.");
                    }

                    if (delegatedUpdate)
                    {
                        return raw;
                    }
                }
                lock (gate)
                {
                    if (!processorReservations.Add(raw))
                    {
                        throw new EffectFactoryConnection.ProcessorAlreadyOwnedException();
                    }
                }

                OrdinaryEffectProcessorAdapter? owningWrapper = null;
                try
                {
                    var processor = owningWrapper = raw switch
                    {
                        PublicGraphEffectProcessor graphEffect => ManagedEffectProcessorFactory.Create(host.Registry,
                            host.Identities, effect, devices, graphEffect,
                            DispatchPublicGraphEffect,
                            () => RequireCall(), GetPublicEffectContext),
                        _ => OrdinaryEffectProcessorFactory.Create(host.Registry, host.Identities, effect, devices, raw, DispatchOrdinary, () => RequireCall())
                    };
                    processor.Admit(factoryCall.Scope.Source.Root, factoryCall.Ordinary?.NativeOwner, devices);
                    lock (gate)
                    {
                        processors.Add(processor);
                    }

                    _ = ObserveProcessor(processor, raw);
                    owningWrapper = null;
                    return processor;
                }
                catch (Exception error) when (owningWrapper is not null)
                {
                    try
                    {
                        owningWrapper.Dispose();
                    }
                    catch (Exception cleanup) { throw new EffectFactoryConnection.OriginalConsumedException(new AggregateException(error, cleanup)); }
                    throw new EffectFactoryConnection.OriginalConsumedException(error);
                }
            }, rejectedReleased: raw => { lock (gate) { processorReservations.Remove(raw); } }, recoverEffectEnumeration: () => correspondence.Current is not null);
            admission = new(factories);
            roots = new((native, position, usage) => admission.Begin(native, position, usage, Begin), CloseSource, created: admission.Created, disposed: SourceDisposed)
            {
                SourceClosing = host.PreDrawReaders.SourceClosing
            };
            items = new(() => correspondence.Current is not null, () => correspondence.Current!.RequireCurrent(),
                beginBatch: BeginItemBatch);
            inputs = new((_, _) => correspondence.Current is not null, ExecuteInput, finalInput: BeforeFinalDrawing,
                finalCompleted: FinalDrawingCompleted, nativeDisposed: FinalDrawingDisposed) { EffectFactories = factories };
            background = new((context, rect, brush, color, native) =>
            {
                if (!FillWorkingBackground(context, rect, color, native))
                {
                    NativeTimelineBackground.Fill(correspondence.Current, context, rect, brush, color, native);
                }
                // 表示される背景は、素材とは別に合成結果へ寄与する。
                // 寄与する範囲がマスクで確認できない場合、合成結果を一つの素材の信号として扱わない。
                if (correspondence.Current is not null && color.A != 0)
                {
                    RequireCall().InputInterpretations[native] = ManagedInputInterpretation.Unavailable;
                }
            });
            wic = new(bitmapProvenance, Image.CaptureOriginal, CanStartNativeInput, CaptureInputReceiver, TryCreatePublicOriginal);
            leaves = new(BeginLeaf, ClosingLeaf, UpdateSelectedSpectrum, BeginTextSource);
            scenes = new(BeginScene);
            composites = new((native, description) => BeginScene(native, description, true), true);
            transitions = new(BeginTransition, () => RequireCall().Scope.RequireCurrent()) { EffectFactories = factories };
            frameBuffers = new(ObserveFrameBuffer);
            Video = new(host, () => correspondence.Current, () =>
            {
                var scope = correspondence.Current;
                var settings = scope?.Settings ?? new YMM4ColorManagementPlugin.ColorPipeline.Projects.ProjectColorSettings();
                // 図形などの標準末端で開かれた動画はブラシの素材として独立に更新される。
                // VideoItem の専用 Update スコープを前提とするソースはここでは選ばない。
                var managed = scope is not null && settings.ParticipationMode == "managed" && current.Value?.ActiveLeaf is null;
                return new VideoInputPolicy
                {
                    ManagedPipelineEnabled = managed,
                    ManualHighPrecisionConversionEnabled = managed,
                    PqInputEnabled = managed,
                    HlgInputEnabled = managed,
                    SdrInputEnabled = managed,
                    ParticipationMode = settings.ParticipationMode,
                    FallbackInputProfile = settings.FallbackInputProfile,
                    SdrRangeMode = "limited",
                    SdrTransferMode = "bt1886",
                    SdrGamutMode = "bt2020",
                    SdrWhiteNits = 100,
                    HlgNominalPeakNits = 1000,
                    HlgSystemGamma = 1.2,
                    Generation = host.Generation
                };
            }, FileReads);
            videoFactories = new(host.Generation, () => host.VideoCreations ?? throw new InvalidOperationException("Host source generation is unavailable."),
                () => Video.GetPolicy(), CaptureInputReceiver, CanStartNativeInput);
            Video.StandardInputCompleted = (item, input, publication) =>
            {
                var call = RequireCall();
                (call.StandardVideoInputs ??= new(ReferenceEqualityComparer.Instance))[input] = (item, publication);
            };
            prefetch = new((native, _) => correspondence.Current is not null && ReferenceEquals(RequireCall().Scope.Native, native), () => Video.GetPolicy(),
                (_, item) =>
                {
                    var scope = RequireCall().Scope;
                    return item is YukkuriMovieMaker.Project.Items.VoiceItem
                        ? NativeInputPreparation.CaptureStockSubtitleColor(generatedInputColors, scope.ColorOperation.InputPlacement.SdrWhiteNits)
                        : NativeInputPreparation.Capture(item, scope.Settings, scope.Definitions, workingPlans);
                },
                capturePreview: () => RequireCall().Scope.Token.Frame.Domain == ExecutionDomain.Preview);
            if (TimelineConfigurationForTests is not null)
            {
                UseWorkingRgbCompositionForTests = true;
            }

            graphics.InputContextRetiring += Image.RetireContext;
        }
        // Install は中核の公開コールバックから呼ばれる。ルートのコンストラクターはファクトリー探索前に監視する。
        // 監視範囲がそろう前に生成されたものは、標準経路を使い続ける。
        internal void Install()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (installed)
                {
                    throw new InvalidOperationException("Generated timeline already installed.");
                }

                installed = true;
            }
            try
            {
                Image.Install();
                videoFactories.Install();
                host.WatchNativeConnection(videoFactories.CpuClosure);
                Video.Install();
                items.Install();
                host.WatchNativeConnection(items.CpuClosure);
                wic.Install();
                host.WatchNativeConnection(wic.CpuClosure);
                leaves.Install();
                host.WatchNativeConnection(leaves.CpuClosure);
                Brushes.Install();
                selectedItemReads.Install();
                scenes.Install();
                host.WatchNativeConnection(scenes.CpuClosure);
                composites.Install();
                host.WatchNativeConnection(composites.CpuClosure);
                transitions.Install();
                host.WatchNativeConnection(transitions.CpuClosure);
                frameBuffers.Install();
                host.WatchNativeConnection(frameBuffers.CpuClosure);
                roots.Install();
                host.WatchNativeConnection(roots.CpuClosure);
                inputs.Install();
                host.WatchNativeConnection(inputs.CpuClosure);
                background.Install();
                host.WatchNativeConnection(background.CpuClosure);
                factories.Install();
                host.WatchNativeConnection(factories.CpuClosure);
                prefetch.Install();
                host.WatchNativeConnection(prefetch.CpuClosure);
                host.WatchNativeConnection(CpuClosure);
                workingConnected = true;
                host.PolicyScopes.WorkingCompositionConnected = true;
            }
            catch { Close(); throw; }
        }

        private void Track(Task proof)
        {
            lock (gate)
            {
                retirements.Add(proof); // 受付済みのコールバックの後片付けは、新規受付を閉じた後に完了することがある。
            }

            _ = ObserveRetirement(proof);
        }
        private async Task ObserveRetirement(Task proof)
        {
            try
            {
                await proof.ConfigureAwait(false);
                lock (gate)
                {
                    retirements.Remove(proof);
                }
            }
            catch (Exception error) { RecordFailure(proof.Exception ?? error); }
        }
        private void RecordFailure(Exception error)
        {
            lock (gate)
            {
                failures.Add(error);
            }

            RetainAfterFailure();

            completion.TrySetException(error); // 失敗を通知しても、処理中の資源はまだ解放できない。
        }
        internal Task Close()
        {
            lock (gate)
            {
                closing = true;
                if (closeStarted)
                {
                    return CpuClosure;
                }

                closeStarted = true;
            }
            _ = CloseAfterPreparation();
            return CpuClosure;
        }

        private async Task CloseAfterPreparation()
        {
            await StopFileReads().ConfigureAwait(false);
            try
            {
                RetireStaticEffectSnapshots();
            }
            catch (Exception error) { RecordFailure(error); }
            var rootDrain = roots.StopUpdates();
            try
            {
                await prefetch.Close().ConfigureAwait(false);
            }
            catch (Exception error) { RecordFailure(error); }
            var proofs = new List<Task> { rootDrain };
            try
            {
                Brushes.Dispose();
            }
            catch (Exception error) { RecordFailure(error); }
            try
            {
                selectedItemReads.Dispose();
            }
            catch (Exception error) { RecordFailure(error); }
            var wicDrain = wic.Close();
            proofs.Add(wicDrain);
            foreach (var close in new Func<Task>[] { videoFactories.Close, () => Image.Close(wicDrain), Video.Close, factories.Close, background.Close, inputs.Close, frameBuffers.Close, transitions.Close, composites.Close, scenes.Close, leaves.Close, items.Close })
            {
                try
                {
                    proofs.Add(close());
                }
                catch (Exception error) { RecordFailure(error); }
            }

            await CloseAsync(proofs).ConfigureAwait(false);
        }
        private async Task CloseAsync(List<Task> proofs)
        {
            try
            {
                await Task.WhenAll(proofs).ConfigureAwait(false);
            }
            catch (Exception error) { RecordFailure(error); }
            var safe = true;
            try
            {
                RetireStaticCompositeSnapshot();
            }
            catch (Exception error) { RecordFailure(error); }
            try
            {
                await RetireItemGraphsForTerminal().ConfigureAwait(false);
            }
            catch (Exception error) { RecordFailure(error); safe = false; }
            try
            {
                await roots.Close().ConfigureAwait(false);
            }
            catch (Exception error) { RecordFailure(error); safe = false; }
            if (!safe)
            {
                return;
            }
            // 標準の生成と画像処理が両方とも終了した。
            // 保持していた CPU 借用は、ネイティブキャッシュの破棄と独立して返却できる。
            try
            {
                bitmapProvenance.Dispose();
            }
            catch (Exception error) { RecordFailure(error); }
            host.Graphics!.InputContextRetiring -= Image.RetireContext;
            // すべてのネイティブコールバックが終了した。
            // 生成途中の失敗で処理器の所有者表に登録されなかったラッパーもここで閉じる。
            try
            {
                CloseDrawingInputs();
            }
            catch (Exception error) { RecordFailure(error); }
            generatedInputColors.Clear();
            lock (workingPlans)
            {
                workingPlans.Clear();
                lastLinearDecodePlan = null;
            }
            lock (workingPrograms)
            {
            }
            host.PolicyScopes.WorkingCompositionConnected = false;
            OrdinaryEffectProcessorAdapter[] remaining;
            lock (gate)
            {
                remaining = processors.ToArray();
            }
            // 全処理器の終了を開始してから、Close が返す CpuClosure をまとめて待つ。
            foreach (var processor in remaining)
            {
                try
                {
                    _ = processor.Close();
                }
                catch (Exception error) { RecordFailure(error); }
            }

            try
            {
                await Task.WhenAll(remaining.Select(processor => processor.CpuClosure)).ConfigureAwait(false);
            }
            catch (Exception error) { RecordFailure(error); }
            // ルートのコールバックは終了済みなので、新しい変換がこのセットへ入ることはない。
            Task[] pending;
            lock (gate)
            {
                pending = retirements.ToArray();
            }

            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception error) { RecordFailure(error); }
            lock (gate)
            {
                if (failures.Count != 0)
                {
                    return;
                }

                completion.TrySetResult();
            }
        }
        public void Dispose() => Close();
    }
}
