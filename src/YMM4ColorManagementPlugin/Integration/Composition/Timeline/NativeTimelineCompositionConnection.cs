using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Background;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.Sources.FileInputs;
using YMM4ColorManagementPlugin.Integration.Sources.FileReads;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using TypedEffectProcessor = YMM4ColorManagementPlugin.Rendering.DirectX.IColorManagedVideoEffectProcessor;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Plugin.Shape;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.Brushes;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.FileSources;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.VideoEffects;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineOutput;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.PublicApi;
using YMM4ColorManagementPlugin.Integration.VideoEffects;
using YMM4ColorManagementPlugin.Integration.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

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
        private readonly IFrameUseFactory managedEffectUses = PipelineComposition.CreateFrameUseFactory();
        private readonly Func<object, bool> requestUpdate;
        private readonly ConditionalWeakTable<object, ICompositeFrameRootRegistration> readers = new();
        private sealed record NativeCanvas(FrameStamp Frame, TimelineFrameBounds Bounds);
        private readonly ConditionalWeakTable<object, NativeCanvas> canvases = new();
        internal long SceneConnectionQueriesSkippedForTests, FrameBufferConnectionQueriesSkippedForTests, RootTailQueriesSkippedForTests, FrozenCropConnectionsForTests;
        internal Action<DirectXTransformOutputLease, ID2D1Image, ID2D1DeviceContext>? BeforeTransitionEffectsForTests;
        internal Action<object, Guid, TimeSpan, bool>? RootEnteredForTests
        {
            get; set;
        }
        private readonly ConditionalWeakTable<object, object> closedSources = new();
        private readonly ConditionalWeakTable<object, Task> sourceClosures = new();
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
        private readonly ThreadLocal<TimelineUpdateScope?> current = new();
        private readonly ConditionalWeakTable<object, EffectPreviewInputBatch.PublishedInputs> publishedEffectInputs = new();
        private readonly object gate = new(); private readonly HashSet<Task> retirements = [];
        // ネイティブの生成処理が、戻った処理器を所有者がすべて登録する前に失敗することがある。
        // ここでは後片付けだけを引き受け、セッション表はパイプラインに一元化する。
        private readonly HashSet<OrdinaryEffectProcessorAdapter> processors = [];
        private readonly HashSet<IVideoEffectProcessor> processorReservations = new(ReferenceEqualityComparer.Instance);
        private readonly List<Exception> failures = [];
        private readonly List<DirectXColorEncodingFrameFactory> failedSlots = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool installed, closing, closeStarted;
        private long nextColorContext;
        private long fanRgbRevision;
        internal Task CpuClosure => completion.Task;
        internal IVideoEffectProcessor? TryConnectVideoEffect(IVideoEffect effect, IGraphicsDevicesAndContext devices,
            IVideoEffectProcessor standard)
        {
            // 外部ファクトリーが内部で生成する処理器は、選択されたエフェクトの借用に含めない。
            if (correspondence.Current is null || EffectFactoryConnection.IsDelegatedFactoryRequest(effect)
                || EffectFactoryConnection.IsNestedFactory || RequireCall().Ordinary?.CallingNative == true)
            {
                return null;
            }

            var adapter = SelectedVideoEffectAdapter.Find(effect);
            return adapter?.Create(effect, devices, standard, commonTransformAvailable: host.Api?.Transform is not null);
        }
        internal NativeTimelineOutputConnection? NativeOutput
        {
            get; set;
        }
        internal bool IsUpdating => current.Value is not null;
        internal Action<object>? AfterReaderRegistrationForTests
        {
            get; set;
        }
        internal Action<DirectXColorEncodingFrameFactory, ColorEncodingDirection?>? SlotCreatedForTests
        {
            get; set;
        }
        internal Action<OrdinaryProcessorBinding>? BeforeOrdinaryForTests
        {
            get; set;
        }
        internal Action<DirectXTransformOutputLease>? AfterOrdinaryOutputForTests
        {
            get; set;
        }
        internal Action<ManagedProcessorBinding>? BeforeManagedForTests
        {
            get; set;
        }
        internal Action<NativeStockLeafObservation>? AfterStockLeafForTests
        {
            get; set;
        }
        internal StockWicBitmapConnection WicForTests => wic;
        internal StockLeafUpdateConnection LeavesForTests => leaves;
        internal Action<NativeTimelineRootScopeConnection.Scope, DirectXTransformOutputLease>? AfterNestedCopyForTests
        {
            get; set;
        }
        internal Action<ISourceOutput>? BeforeCanonicalInputForTests
        {
            get; set;
        }
        internal Action<ISourceOutput, ISourceOutput>? BeforeGeneratedEffectsForTests
        {
            get; set;
        }
        internal Action<string, DirectXCompletionMarker?>? CompletionProbeForTests
        {
            get; set;
        }
        internal NativeTimelineCompositionConnection(HostComposition host, Func<object, bool> requestUpdate, bool fileReadsEnabled = true)
        {
            this.host = host ?? throw new ArgumentNullException(nameof(host));
            this.fileReadsEnabled = fileReadsEnabled;
            FileReads = new(host, bitmapProvenance, TryEnterFileRead, ExitFileRead);
            Brushes = new(FanDrawingTarget, ReadSceneBrush, FileReads, PrepareFileBrush, HoldFileBrush, () => current.Value is not null,
                frame => RequireCall().HoldPublicFrame(frame))
            {
                PrepareStandardFileImage = PrepareStandardFileBrush
            };
            selectedItemReads = new(UpdateSelectedItem, BeginSelectedStandardUpdate, CloseSelectedItem, SourceDisposed);
            UpdatedTimelineReads = new(host, FindUpdatedTimelineSource, TryGetCanvas,
                (source, frame, execution, context, displayActive) =>
                    NativeOutput?.RequestDeferral(source, frame, execution, context, displayActive));
            Image = new(host, bitmapProvenance, Track);
            bitmapProvenance.OriginalRetired = Image.RetireBitmap;
            this.requestUpdate = requestUpdate ?? throw new ArgumentNullException(nameof(requestUpdate));
            var graphics = host.Graphics ?? throw new ArgumentException("Native graphics composition required.", nameof(host));
            correspondence = new(host.Frames, new FrameExecutionScope(host.Frames), host.PolicyScopes, host.Projects, host.Identities,
                (root, native) => graphics.Observe(root, native.DeviceContext).Identity, PublishRoot);
            correspondence.RootFrameRetired = ReleaseClosedItemGraphs;
            correspondence.ItemRetiring = source => RetireStaticEffectSnapshotsForSource(source.Source);
            correspondence.RequiresGraphRetirement = native => { lock (gate) { return itemGraphEvaluations.ContainsKey(native); } };
            factories = new((effect, devices, raw) =>
            {
                if (correspondence.Current is null)
                {
                    return raw;
                }

                var factoryCall = RequireCall();
                var alreadyManaged = raw is IColorManagedVideoEffectProcessor or TypedEffectProcessor;
                var selected = alreadyManaged ? null : SelectedVideoEffectAdapter.Find(effect);
                var nestedFactory = EffectFactoryConnection.IsNestedFactory;
                var delegatedUpdate = factoryCall.Ordinary?.CallingNative == true;
                if (nestedFactory || delegatedUpdate)
                {
                    if (alreadyManaged || selected is not null)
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

                IVideoEffectProcessor nativeProcessor = raw;
                OrdinaryEffectProcessorAdapter? owningWrapper = null;
                try
                {
                    if (selected is not null)
                    {
                        nativeProcessor = selected.CreateOrStandard(effect, devices, raw, commonTransformAvailable: host.Api?.Transform is not null);
                    }

                    var managed = nativeProcessor is IColorManagedVideoEffectProcessor or TypedEffectProcessor;
                    var processor = owningWrapper = managed
                        ? ManagedEffectProcessorFactory.Create(host.Registry, host.Identities, effect, devices, nativeProcessor, DispatchManaged, () => RequireCall())
                        : OrdinaryEffectProcessorFactory.Create(host.Registry, host.Identities, effect, devices, nativeProcessor, DispatchOrdinary, () => RequireCall());
                    processor.Admit(factoryCall.Scope.Source.Root, factoryCall.Ordinary?.NativeOwner, devices);
                    lock (gate)
                    {
                        processors.Add(processor);
                    }

                    _ = ObserveProcessor(processor, raw);
                    owningWrapper = null;
                    return processor;
                }
                catch (Exception error)
                {
                    if (owningWrapper is null && ReferenceEquals(nativeProcessor, raw))
                    {
                        throw;
                    }

                    try
                    {
                        if (owningWrapper is not null)
                        {
                            owningWrapper.Dispose();
                        }
                        else
                        {
                            nativeProcessor.Dispose();
                        }
                    }
                    catch (Exception cleanup) { throw new EffectFactoryConnection.OriginalConsumedException(new AggregateException(error, cleanup)); }
                    throw new EffectFactoryConnection.OriginalConsumedException(error);
                }
            }, rejectedReleased: raw => { lock (gate) { processorReservations.Remove(raw); } }, recoverEffectEnumeration: () => correspondence.Current is not null);
            admission = new(factories);
            roots = new((native, position, usage) => admission.Begin(native, position, usage, Begin), CloseSource, created: admission.Created, disposed: SourceDisposed);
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
                var managed = scope is not null && settings.ParticipationMode == "managed";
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
            }, scope => current.Value is { } call && ReferenceEquals(call.Scope, scope) && CanHandOffUpdateGraph(call), FileReads);
            videoFactories = new(host.Generation, () => host.VideoCreations ?? throw new InvalidOperationException("Host source generation is unavailable."),
                () => Video.GetPolicy(), CaptureInputReceiver, CanStartNativeInput);
            Video.StandardInputCompleted = (item, input) =>
            {
                var call = RequireCall();
                (call.StandardVideoInputs ??= new(ReferenceEqualityComparer.Instance))[input] = item;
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

        private BrushCompositionConnection.Target? FanDrawingTarget(BrushCompositionConnection.Target? previous)
        {
            if (current.Value is not { } call)
            {
                return null;
            }

            var white = call.Scope.ColorOperation.InputPlacement.SdrWhiteNits;
            if (previous is { } known && known.PlacementWhite == white)
            {
                return known;
            }

            // 標準の扇形が描くのは合成前の sRGB。配置時に同じ基準白を使う。
            var color = generatedInputColors.Prepare(source: null, sdrPlacementWhiteNits: white).FrameColor.Resolved
                ?? throw new InvalidOperationException("Native fan drawing color was not resolved.");
            return new(color, white, UseFanFileColor: true);
        }
        private INativeRootUpdateScope? Begin(object native, TimeSpan position, TimelineSourceUsage usage)
        {
            var placementRevision = Ymm4ProjectAdapter.CurrentEffectPlacementRevision;
            long colorContext;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                colorContext = checked(++nextColorContext);
            }
            var parent = current.Value;
            lock (gate)
            {
                if (directCompositeOwners.ContainsKey(native))
                {
                    throw new InvalidOperationException("The parent drawing still owns this composite child's command list.");
                }
            }

            if (parent is null)
            {
                ConfigureWorkingFixture(native);
            }

            if (parent is null && (scenes.HasUnmanagedCall || composites.HasUnmanagedCall || transitions.HasUnmanagedCall))
            {
                return null;
            }

            if (parent is not null)
            {
                if ((parent.Ordinary is not null || parent.Scope.Inputs.IsExecuting)
                    && (parent.SceneBrush is null || parent.Ordinary?.CallingNative != true))
                {
                    throw new NotSupportedException("Nested generated root requires an idle Scene parent.");
                }

                if (parent.Scene is { } scene)
                {
                    scene.CheckChild(native);
                }
                else if (parent.SceneBrush is { } brush)
                {
                    brush.RequireSource(native, position, usage);
                }
                else
                {
                    throw new NotSupportedException("Nested generated root requires its exact Scene parent.");
                }
            }
            var root = parent?.Scope.Source.Root ?? host.Identities.Get(native);
            if (parent is null)
            {
                // 前の更新を対象とするCPU要求を、同じフレームが現在の間に提出する。
                // 標準Outputの返却クエリーは、この提出より後ろの同じGPUキューにある。
                CompletePreviousQueuedRoot(native);
                PumpCpuReads(native);
                NativeOutput?.Retire(native);
                PumpCpuReads(native);
                var retired = host.Frames.DrainNativePreviewUpdates(root);
                if (retired != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Previous native Preview Update is not retired: " + retired);
                }

                SweepInactiveStaticEffectSnapshots();
            }
            var nativeUse = host.Graphics!.EnterRoot(root);
            NativeTimelineRootScopeConnection.Scope? acquiredScope = null;
            TimelineUpdateScope? acquiredCall = null;
            try
            {
                var scope = parent is null ? (NativeTimelineRootScopeConnection.Scope?)correspondence.Begin(native, position, usage) : correspondence.BeginNested(native, usage, parent.Scope);
                acquiredScope = scope;
                if (scope is null)
                {
                    nativeUse.Dispose();
                    return null;
                }
                if (parent is null)
                {
                    ReleasePreviousItemGraphs(native);
                }

                RootEnteredForTests?.Invoke(native, scope.TimelineId, position, scope.IsNested);
                if (parent?.Scene is { } exact && scope.TimelineId != exact.SceneId)
                {
                    scope.Dispose();
                    throw new InvalidOperationException("Nested factory returned a different Scene.");
                }
                var call = new TimelineUpdateScope(this, scope, colorContext, nativeUse, parent)
                {
                    NativePosition = position,
                    NativeUsage = usage,
                    PreviewEffectInputs = parent?.PreviewEffectInputs ?? (parent is null && scope.Token.Frame.Domain == ExecutionDomain.Preview
                        ? new(placementRevision, scope.Token.Frame) : null)
                };
                acquiredCall = call;
                current.Value = call;
                call.EnterWorkingPrecision();
                PrepareWorkingBackground(call);
                return call;
            }
            catch (Exception primary)
            {
                try
                {
                    if (acquiredCall is not null)
                    {
                        acquiredCall.Fault(primary);
                        acquiredCall.Dispose();
                    }
                    else if (acquiredScope is not null)
                    {
                        acquiredScope.Fault(primary);
                        acquiredScope.Dispose();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException("Working root admission and return failed", primary, cleanup); }
                finally { nativeUse.Dispose(); }
                throw;
            }
        }
        private TimelineUpdateScope RequireCall()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
            }

            var call = current.Value ?? throw new InvalidOperationException("Native generated input has no root callback.");
            call.Scope.RequireCurrent();
            return call;
        }
        private INativeSceneCompositionScope? BeginScene(object native, TimelineItemSourceDescription description) => BeginScene(native, description, false);
        private INativeSceneCompositionScope? BeginScene(object native, TimelineItemSourceDescription description, bool composite)
        {
            if (current.Value is null)
            {
                return null;
            }

            var call = RequireCall();
            if (call.Ordinary is not null || call.Scope.Inputs.IsExecuting || call.Scene is not null)
            {
                throw new InvalidOperationException("Scene composition requires an idle native root callback.");
            }

            YukkuriMovieMaker.Project.Items.IVideoItem item = composite ? SceneCompositionConnection.ObserveCompositeItem(native) : SceneCompositionConnection.ObserveItem(native);
            if (!call.Scope.ContainsItem(item))
            {
                throw new InvalidOperationException("Native Scene item is outside its parent Timeline.");
            }

            var scope = new SceneCall(this, call, native, item, composite);
            scope.CheckSource();
            call.Scene = scope;
            return scope;
        }
        private interface IComposedInput
        {
            DirectXTransformOutputLease? Copy
            {
                get;
            }
            ManagedInputInterpretation InputInterpretation
            {
                get;
            }
            void RequireForInput(ISourceOutput actual);
        }
        private INativeRootUpdateScope? BeginTransition(object native, TimelineItemSourceDescription description)
        {
            if (current.Value is null)
            {
                return null;
            }

            var call = RequireCall();
            if (call.Ordinary is not null || call.Scene is not null || call.Transition is not null || call.Scope.Inputs.IsExecuting)
            {
                throw new InvalidOperationException("Transition requires an idle native item callback.");
            }

            var item = TransitionCompositionConnection.ObserveItem(native);
            if (!call.Scope.ContainsItem(item))
            {
                throw new InvalidOperationException("Transition item is outside its native root.");
            }

            var scope = new TransitionCall(this, call, native, item);
            call.Transition = scope;
            return scope;
        }
        private sealed class TransitionCall : INativeTransitionScope, IComposedInput
        {
            private readonly NativeTimelineCompositionConnection owner;
            private readonly TimelineUpdateScope parent;
            private readonly object native;
            private readonly FrameItemUpdateBatch permit;
            internal readonly YukkuriMovieMaker.Project.Items.TransitionItem Item;
            private readonly Branch before, after;
            private ISourceOutput? output;
            private bool joined, closed;

            private sealed class Branch(object native, IGraphicsDevicesAndContext graphics)
            {
                internal object Native => native;
                internal IGraphicsDevicesAndContext Graphics => graphics;
                internal ItemReceipt? Receipt;
                internal SceneCall? Scene;
                internal ItemOutput? Copy;
            }

            internal TransitionCall(NativeTimelineCompositionConnection owner, TimelineUpdateScope parent, object native, YukkuriMovieMaker.Project.Items.TransitionItem item)
            {
                this.owner = owner;
                this.parent = parent;
                this.native = native;
                Item = item;
                var beforeNative = TransitionCompositionConnection.ObserveBefore(native);
                var afterNative = TransitionCompositionConnection.ObserveAfter(native);
                before = new(beforeNative, TransitionCompositionConnection.ObserveGraphics(beforeNative));
                after = new(afterNative, TransitionCompositionConnection.ObserveGraphics(afterNative));
                RequireNativeFacts();
                var beforeContext = before.Graphics.DeviceContext.NativePointer;
                var afterContext = after.Graphics.DeviceContext.NativePointer;
                if (beforeContext == 0 || afterContext == 0 || beforeContext == afterContext
                    || beforeContext == parent.Scope.Context.NativePointer || afterContext == parent.Scope.Context.NativePointer)
                {
                    throw new NotSupportedException("The two standard transition branches require independent device contexts.");
                }

                permit = owner.host.Frames.BeginItemBatch(parent.Scope.Source, parent.Scope.Token);
            }

            internal object ReadItem() => TransitionCompositionConnection.ObserveItem(native);

            internal void RequireNativeFacts()
            {
                if (!ReferenceEquals(ReadItem(), Item) || !ReferenceEquals(before.Native, TransitionCompositionConnection.ObserveBefore(native))
                    || !ReferenceEquals(after.Native, TransitionCompositionConnection.ObserveAfter(native)))
                {
                    throw new InvalidOperationException("Native Transition item/branches changed during Update.");
                }
            }

            public INativeTransitionBranchScope BeginBranch(object branch)
            {
                RequireNativeFacts();
                var selected = ReferenceEquals(branch, before.Native) ? before : ReferenceEquals(branch, after.Native) ? after
                    : throw new InvalidOperationException("The standard callback selected an unknown Transition branch.");
                if (!ReferenceEquals(selected.Graphics, TransitionCompositionConnection.ObserveGraphics(branch)))
                {
                    throw new InvalidOperationException("The Transition branch drawing context changed.");
                }

                var previous = owner.current.Value;
                var nativeUse = owner.host.Graphics!.EnterRoot(parent.Scope.Source.Root);
                NativeTimelineRootScopeConnection.Scope? scope = null;
                TimelineUpdateScope? call = null;
                try
                {
                    scope = owner.correspondence.BeginTransitionBranch(parent.Scope, permit, Item, branch, selected.Graphics);
                    if (scope.Identity.NativeD2dDeviceIdentity != parent.Scope.Identity.NativeD2dDeviceIdentity
                        || scope.Token.Context.DeviceId != permit.ParentToken.Context.DeviceId
                        || scope.Token.Context.QueueId != permit.ParentToken.Context.QueueId)
                    {
                        throw new InvalidOperationException("The Transition branch does not use the parent's drawing device and queue.");
                    }

                    long colorContext;
                    lock (owner.gate)
                    {
                        colorContext = checked(++owner.nextColorContext);
                    }

                    call = new TimelineUpdateScope(owner, scope, colorContext, nativeUse, itemRestore: previous)
                    {
                        PreviewEffectInputs = parent.PreviewEffectInputs,
                    };
                    owner.current.Value = call;
                    call.EnterWorkingPrecision();
                    var scene = new SceneCall(owner, call, branch, Item, transition: this);
                    var update = new BranchUpdate(this, selected, scene, call);
                    call.Scene = scene;
                    return update;
                }
                catch (Exception error)
                {
                    try
                    {
                        if (call is not null)
                        {
                            call.Fault(error);
                            call.Dispose();
                        }
                        else
                        {
                            scope?.Fault(error);
                            scope?.Dispose();
                        }
                    }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                    finally
                    {
                        if (call is null)
                        {
                            nativeUse.Dispose();
                        }

                        owner.current.Value = previous;
                    }

                    throw;
                }
            }

            private sealed class BranchUpdate(TransitionCall transition, Branch branch, SceneCall scene, TimelineUpdateScope call) : INativeTransitionBranchScope
            {
                private bool complete, closed;
                public ID2D1Image ReadChild(IDrawable nativeChild) => scene.ReadChild(nativeChild);
                public void UpdateEffects(EffectDescription description, IEnumerable<IVideoEffect> effects) => scene.UpdateEffects(description, effects);

                public void Complete()
                {
                    scene.Complete();
                    var copy = scene.Copy!;
                    var scope = call.Scope;
                    // 描画側の分岐結果と、親が色・画素の由来に使う子合成済み画像を一緒に返す。
                    transition.owner.host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)copy.Retain(), copy.Use);
                    call.FinalOutputs.Add(copy);
                    call.Complete();
                    branch.Copy = new(copy.Use, copy.Info);
                    complete = true;
                }

                public void Fault(Exception cause) => call.Fault(cause);

                public void Dispose()
                {
                    if (closed)
                    {
                        return;
                    }

                    closed = true;
                    var errors = new List<Exception>();
                    try { scene.Dispose(); }
                    catch (Exception error)
                    {
                        errors.Add(error);
                        call.Fault(error);
                        // 自分が所有する接続を外して、失敗した分岐のスコープと画像も返す。
                        if (ReferenceEquals(call.Scene, scene))
                        {
                            call.Scene = null;
                        }
                    }

                    try { call.Dispose(); }
                    catch (Exception error) { errors.Add(error); }
                    var receipt = call.CompletedItem;
                    call.CompletedItem = null;
                    if (complete && errors.Count == 0)
                    {
                        if (receipt is not null)
                        {
                            branch.Scene = scene;
                            branch.Receipt = receipt;
                            return;
                        }

                        errors.Add(new InvalidOperationException("Transition branch did not publish its result."));
                    }

                    try { receipt?.Dispose(); }
                    catch (Exception error) { errors.Add(error); }
                    if (errors.Count != 0)
                    {
                        throw new AggregateException("Transition branch callback did not return normally.", errors);
                    }
                }
            }

            public void JoinBranches()
            {
                parent.Scope.RequireCurrent();
                RequireNativeFacts();
                if (closed || joined)
                {
                    throw new InvalidOperationException("The Transition branch join was repeated or closed.");
                }

                var first = RequireBranch(before);
                var second = RequireBranch(after);
                // 標準の分岐実行順は問わず、親に渡す色・参照は前後の固定順で取り込む。
                Copy = owner.ImportItemReceipt(parent, first, RequirePermit, before.Copy);
                owner.ImportItemReceipt(parent, second, RequirePermit);
                joined = true;
            }

            private ItemReceipt RequireBranch(Branch branch)
            {
                if (branch.Scene is not { } scene || branch.Receipt is not { } receipt || branch.Copy is null
                    || receipt.Token.Frame.UpdateSequence != permit.ParentToken.Frame.UpdateSequence
                    || receipt.Token.Frame.Position != permit.ParentToken.Frame.Position)
                {
                    throw new InvalidOperationException("The native Transition branch did not reach the join.");
                }

                scene.RequireJoinedBranchFinal();
                return receipt;
            }

            private void RequirePermit()
            {
                if (permit.Rejection is { } reason)
                {
                    throw new InvalidOperationException("Transition branch parent permit changed: " + reason);
                }
            }

            public DirectXTransformOutputLease? Copy { get; private set; }
            public ManagedInputInterpretation InputInterpretation { get; private set; } = ManagedInputInterpretation.Unavailable;
            public void BeforeSourceUpdate(ITransitionSource source)
            {
                if (source is not (YMM4ColorManagementPlugin.Rendering.DirectX.IColorTransitionSource or IColorManagedTransitionSource))
                {
                    return;
                }

                RequireNativeFacts();
                if (closed || !joined || parent.Ordinary is not null)
                {
                    throw new InvalidOperationException("Transition source started before its branches finished.");
                }

                RequireBranch(before);
                RequireBranch(after);

                var color = parent.Working.FrozenColor ?? throw new InvalidOperationException("Transition working color is unavailable.");
                owner.transitions.NotifyWorkingColor(source, color, parent.Scope.ColorOperation.InputPlacement.SdrWhiteNits);
            }
            public void Complete()
            {
                parent.Scope.RequireCurrent();
                RequireNativeFacts();
                if (closed || !joined || parent.Ordinary is not null)
                {
                    throw new InvalidOperationException("Transition did not drain its two native branches.");
                }

                RequireBranch(before);
                RequireBranch(after);
                InputInterpretation = ManagedInputInterpretation.Merge([before.Scene!.InputInterpretation, after.Scene!.InputInterpretation]);
                output = TransitionCompositionConnection.ObserveOutput(native);
                RequireForInput(output);
                parent.ComposedInputs[output] = this;
            }
            public void RequireForInput(ISourceOutput actual)
            {
                parent.Scope.RequireCurrent();
                RequireNativeFacts();
                if (!ReferenceEquals(owner.RequireCall(), parent) || !ReferenceEquals(output, actual) || !joined || Copy is null)
                {
                    throw new InvalidOperationException("Transition Canonical input changed.");
                }

                RequireBranch(before);
                RequireBranch(after);
                TransitionCompositionConnection.RequireOutput(native, actual);
                // 独立してコピーした二つの分岐は、同じルートの既存セットと FinalOutputs に準備する。
                // 最初のリースから合成グラフを作った後も、
                // 二つ目の入力に対する依存と借用を維持する。
            }
            public void Fault(Exception cause) => parent.Scope.Fault(cause);
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                var errors = new List<Exception>();
                if (ReferenceEquals(parent.Transition, this))
                {
                    parent.Transition = null;
                }
                else
                {
                    errors.Add(new InvalidOperationException("The Transition callback no longer owns the parent stack."));
                }

                try { permit.Dispose(); }
                catch (Exception error) { errors.Add(error); }
                foreach (var branch in new[] { before, after })
                {
                    try { branch.Receipt?.Dispose(); }
                    catch (Exception error) { errors.Add(error); }
                }

                if (errors.Count != 0)
                {
                    throw new AggregateException("Transition branch receipts did not return.", errors);
                }
            }
        }
        private sealed partial class SceneCall : INativeTransitionBranchScope, IComposedInput
        {
            private readonly NativeTimelineCompositionConnection owner; private readonly TimelineUpdateScope parent; private readonly object native;
            private readonly YukkuriMovieMaker.Project.Items.IVideoItem item; private readonly YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext graphics;
            private readonly bool composite;
            private readonly TransitionCall? transition;
            private object ActualItem => transition is not null ? transition.ReadItem() : composite ? SceneCompositionConnection.ObserveCompositeItem(native) : SceneCompositionConnection.ObserveItem(native);
            private object? ActualChild => (transition is not null ? TransitionCompositionConnection.Child : composite ? SceneCompositionConnection.CompositeChild : SceneCompositionConnection.ChildSource).GetValue(native);
            private YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext ActualGraphics => transition is not null ? TransitionCompositionConnection.ObserveGraphics(native) : composite ? SceneCompositionConnection.ObserveCompositeGraphics(native) : SceneCompositionConnection.ObserveGraphics(native);
            private ISourceOutput ActualOutput => composite ? SceneCompositionConnection.ObserveCompositeOutput(native) : nativeEmpty ? SceneCompositionConnection.ObserveEmptyOutput(native) : SceneCompositionConnection.ObserveOutput(native);
            private readonly ExecutionContextStamp nativeContext; private readonly DirectXFrameIdentityOwner nativeIdentity; private readonly int thread = Environment.CurrentManagedThreadId;
            private object? child; private ISourceOutput? output;
            private ID2D1Image? connectedImage;
            private bool closed, nativeEmpty, sceneSelected; private nint imagePointer;
            private nint branchImage;
            private (YukkuriMovieMaker.Plugin.Effects.IVideoEffect Effect, IVideoEffectProcessor Processor)[] branchProcessors = [];
            internal Guid SceneId
            {
                get; private set;
            }
            public DirectXTransformOutputLease? Copy
            {
                get; private set;
            }
            internal bool IsCompositeSnapshotCandidate => composite && transition is null;
            public ManagedInputInterpretation InputInterpretation { get; private set; } = ManagedInputInterpretation.Unavailable;
            internal SceneCall(NativeTimelineCompositionConnection owner, TimelineUpdateScope parent, object native, YukkuriMovieMaker.Project.Items.IVideoItem item, bool composite = false, TransitionCall? transition = null)
            {
                this.owner = owner;
                this.parent = parent;
                this.native = native;
                this.item = item;
                this.composite = composite;
                this.transition = transition;
                SceneId = composite || transition is not null ? parent.Scope.TimelineId : ((YukkuriMovieMaker.Project.Items.SceneItem)item).SceneId;
                graphics = ActualGraphics;
                nativeIdentity = transition is null ? parent.Scope.ObserveInputIdentity(graphics) : parent.Scope.Identity;
                var stamp = nativeIdentity.Stamp;
                nativeContext = new(stamp.ContextId, stamp.DeviceId, stamp.QueueId, parent.Scope.Token.Context.DeviceGeneration);
            }
            internal void CheckSource()
            {
                if (thread != Environment.CurrentManagedThreadId)
                {
                    throw new InvalidOperationException("Native Scene callback changed thread.");
                }

                RequireNativeSource();
            }

            private void RequireNativeSource()
            {
                transition?.RequireNativeFacts();
                if (!ReferenceEquals(ActualItem, item)
                    || sceneSelected && (SceneCompositionConnection.SelectedSceneId.GetValue(native) is not Guid selectedId || selectedId != SceneId)
                    || !ReferenceEquals(ActualGraphics, graphics) || !nativeIdentity.IsCurrent(graphics.DeviceContext)
                    || nativeContext.DeviceGeneration != parent.Scope.Token.Context.DeviceGeneration
                    || nativeContext.DeviceId != parent.Scope.Token.Context.DeviceId || nativeContext.QueueId != parent.Scope.Token.Context.QueueId)
                {
                    throw new InvalidOperationException("Native Scene item/context changed during composition.");
                }

                if (nativeIdentity.NativeD2dDeviceIdentity != parent.Scope.Identity.NativeD2dDeviceIdentity)
                {
                    throw new InvalidOperationException("Native Scene uses another D2D device.");
                }
            }
            private void Check()
            {
                ObjectDisposedException.ThrowIf(closed, this);
                CheckSource();
                if (!ReferenceEquals(owner.RequireCall(), parent) || !ReferenceEquals(parent.Scene, this))
                {
                    throw new InvalidOperationException("Native Scene composition changed parent scope.");
                }
            }
            internal void CheckChild(object nativeChild)
            {
                Check();
                if (Copy is not null || DirectChild is not null || !ReferenceEquals(ActualChild, nativeChild))
                {
                    throw new InvalidOperationException("Native nested factory/Update does not match the exact Scene child.");
                }

                if (!composite && transition is null)
                {
                    SceneId = (Guid)SceneCompositionConnection.SelectedSceneId.GetValue(native)!;
                    sceneSelected = true;
                }
                child = nativeChild;
            }
            internal void AcceptChild(object nativeChild, DirectXTransformOutputLease copy, ManagedInputInterpretation interpretation)
            {
                CheckSource();
                var current = owner.RequireCall();
                var childColor = current.Working ?? throw new InvalidOperationException("Completed Scene has no working color.");
                if (closed || Copy is not null || !ReferenceEquals(current.Parent, parent) || !ReferenceEquals(parent.Scene, this) || !ReferenceEquals(child, nativeChild)
                    || !ReferenceEquals(ActualChild, nativeChild) || copy.Info.Frame != parent.Scope.Token.Frame || copy.Info.Context != parent.Scope.Token.Context
                    || copy.Info.Stage != FrameStage.WorkingRgb || copy.Info.RgbSemantics != childColor.RgbSemantics
                    || !copy.Info.PixelEncoding.Equals(childColor.Encoding) || copy.Info.Encoding != childColor.Pixels)
                {
                    throw new InvalidOperationException("Completed Scene subgraph differs from its admitted parent.");
                }

                Copy = copy;
                InputInterpretation = interpretation.WithProjectBasis(parent.Scope.ProjectEffectColor);
                InputInterpretation = InputInterpretation.WithProcessingBasis(childColor.Encoding, childColor.Semantics).WithoutSourcePeak();
            }
            public ID2D1Image ReadChild(YukkuriMovieMaker.Player.Video.IDrawable nativeChild)
            {
                Check();
                if (!ReferenceEquals(child, nativeChild))
                {
                    throw new InvalidOperationException("Native Scene child changed before read.");
                }

                if (DirectChild is not null)
                {
                    return ReadDirectChild(nativeChild);
                }

                if (Copy is null)
                {
                    throw new NotSupportedException("Native Scene has no completed Working RGB child copy.");
                }
                // 不変の子入力の接続で行うのはグラフの記録まで。
                // 対応するキャプチャーか Draw が使用を終えるまで、親がリースを保持する。
                if (connectedImage is null)
                {
                    connectedImage = Copy.RetainNativeImage(parent.Scope.Context);
                    parent.Resources.Add(connectedImage);
                    Interlocked.Increment(ref owner.SceneConnectionQueriesSkippedForTests);
                }
                imagePointer = connectedImage.NativePointer;
                if (imagePointer == 0)
                {
                    throw new InvalidOperationException("Completed Scene copy image absent.");
                }

                return connectedImage;
            }
            public void Complete()
            {
                Check();
                if (Copy is null && !composite && transition is null)
                {
                    SceneId = (Guid)SceneCompositionConnection.SelectedSceneId.GetValue(native)!;
                    sceneSelected = true;
                    var empty = SceneCompositionConnection.ObserveEmptyOutput(native);
                    var graph = empty.Output;
                    using var producer = DirectXCompletionMarker.Acquire(parent.Scope.Identity, parent.Scope.Context);
                    if (producer.Enqueue(parent.Scope.Token.Context) != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Native empty Scene producer rejected.");
                    }

                    var clock = Stopwatch.StartNew();
                    CompositeFrameStatus result;
                    while ((result = producer.Poll(parent.Scope.Token.Context)) == CompositeFrameStatus.Busy)
                    {
                        if (clock.Elapsed > TimeSpan.FromSeconds(10))
                        {
                            throw new TimeoutException("Native empty Scene producer pending.");
                        }

                        Thread.Yield();
                    }
                    if (result != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Native empty Scene producer failed: " + result);
                    }

                    Check();
                    if (!ReferenceEquals(SceneCompositionConnection.ObserveEmptyOutput(native), empty))
                    {
                        throw new InvalidOperationException("Native empty Scene changed during completion.");
                    }

                    var copy = NativeComposedRootFrame.Acquire(owner.host.Frames, parent.Scope.Source, parent.Scope.Token, parent.Scope.Identity, parent.Scope.Context,
                        new(owner.host.Generation, parent.Scope.Token.Frame.Generation, owner.host.Generation, parent.Scope.Identity.Stamp.DeviceGeneration, "ymm4-native-empty-scene", 1),
                        graph, graph, [], producer, working: parent.Working, workingDefinitions: parent.Scope.Definitions.View);
                    parent.Resources.Add(copy);
                    parent.FinalOutputs.Add(copy);
                    owner.host.Frames.StageManagedRetained(parent.Scope.Source, parent.Scope.Token, (ITransformOutputLease)copy.Retain(), copy.Use);
                    Copy = copy;
                    nativeEmpty = true;
                    output = empty;
                    imagePointer = graph.NativePointer;
                    RequireForInput(empty);
                    parent.ComposedInputs[empty] = this;
                    return;
                }
                if (Copy is null && DirectChild is null || imagePointer == 0)
                {
                    throw new NotSupportedException("Native Scene did not consume its Working RGB subgraph.");
                }

                if (transition is not null)
                {
                    RequireBranchFinal();
                    return;
                }
                output = ActualOutput;
                RequireForInput(output);
                parent.ComposedInputs[output] = this;
            }
            public void RequireForInput(ISourceOutput actual)
            {
                CheckSource();
                parent.Scope.RequireCurrent();
                if (!ReferenceEquals(owner.RequireCall(), parent) || !ReferenceEquals(output, actual) || !ReferenceEquals(ActualOutput, actual)
                    || (!composite && actual.Output.NativePointer != imagePointer)
                    || (DirectChild is { } direct ? !IsDirectChildCurrent(direct) :
                        Copy is null || Copy.Info.Frame != parent.Scope.Token.Frame || Copy.Info.Context != parent.Scope.Token.Context))
                {
                    throw new InvalidOperationException("Native Scene input provenance changed.");
                }

                if (composite)
                {
                    SceneCompositionConnection.RequireCompositeGraph(native, imagePointer, actual);
                }
            }
            public void UpdateEffects(EffectDescription description, IEnumerable<YukkuriMovieMaker.Plugin.Effects.IVideoEffect> effects)
            {
                Check();
                if (transition is null || Copy is null || parent.Ordinary is not null)
                {
                    throw new InvalidOperationException("Transition effects have no idle copied child.");
                }

                TransitionCompositionConnection.RequireCrop(native, imagePointer);
                var selected = effects.ToArray();
                var processors = TransitionCompositionConnection.ObserveProcessors(native);
                branchProcessors = processors.ToArray();
                using var sequence = new NativeEffectSequence(item, processors, selected, Check);
                sequence.RequireWarmAdmission(native, processor => owner.RequireProcessorAdmission(processor, parent, native, graphics));
                var positions = sequence.Entries.Select((entry, index) => (entry, index)).Select(p => p.index).ToArray();
                var working = parent.Working;
                var color = new EffectColorState(working.Encoding, new("transition-canonical-input", ColorEncoding.Canonical, false, 0),
                    new([], "transition-canonical-input"), parent.ColorContext, working.Semantics, InputInterpretation);
                ID2D1Image image = TransitionCompositionConnection.ObserveCrop(native);
                var initial = Copy;
                var frozenInput = false;
                // ネイティブ分岐は、エフェクトや Drawing を実行する前に完了済みの子をキャンバスで切り抜く。
                // 加工済みのグラフと描画範囲を、既存の派生所有者が保持する。
                // 加工前の Copy から変換を始めると、この切り抜きを通らない。
                var scope = parent.Scope;
                var cropDescription = TransitionCompositionConnection.ObserveCropDescription(native, imagePointer);
                var nativeBounds = scope.Context.GetImageLocalBounds(image);
                var frozen = Copy.TryCreateFrozenCrop(scope.Context, cropDescription.Rectangle, cropDescription.Border, cropDescription.Precision, cropDescription.Cached,
                    new(nativeBounds.Left, nativeBounds.Top, nativeBounds.Right, nativeBounds.Bottom));
                if (frozen is not null)
                {
                    initial = frozen;
                    frozenInput = true;
                    parent.Resources.Add(initial);
                    Check();
                    if (cropDescription != TransitionCompositionConnection.ObserveCropDescription(native, imagePointer)
                        || image.NativePointer != TransitionCompositionConnection.ObserveCrop(native).NativePointer)
                    {
                        throw new InvalidOperationException("Transition crop changed during immutable graph construction.");
                    }

                    image = frozen.RetainNativeImage(scope.Context);
                    parent.Resources.Add(image);
                    Interlocked.Increment(ref owner.FrozenCropConnectionsForTests);
                }
                else
                {
                    using var proof = DirectXCompletionMarker.Acquire(scope.Identity, scope.Context);
                    if (proof.Enqueue(scope.Token.Context) != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Transition crop producer rejected");
                    }

                    var timer = Stopwatch.StartNew();
                    CompositeFrameStatus status;
                    while ((status = proof.Poll(scope.Token.Context)) == CompositeFrameStatus.Busy)
                    {
                        if (timer.Elapsed > TimeSpan.FromSeconds(10))
                        {
                            throw new TimeoutException("Transition crop producer");
                        }

                        Thread.Yield();
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Transition crop producer failed");
                    }

                    using var derived = DirectXDerivedFrameInput.Acquire(scope.Identity, scope.Context, Copy.Retain(), Copy.Info, image,
                        PipelineComposition.CreateFrameUseFactory(), proof, Check, acquireInput: false);
                    initial = derived.RetainOutput();
                    parent.Resources.Add(initial);
                }
                owner.host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)initial.Retain(), initial.Use);
                EffectSequenceState active;
                var internalBranch = false;
                if (frozenInput && owner.TryBeginInternalBranch(parent, native, sequence, positions, initial, color, working, image, Check, graphics, out var admitted))
                {
                    active = admitted!;
                    internalBranch = true;
                }
                else
                {
                    active = new EffectSequenceState(Check, graphics, sequence, positions, initial, color, native) { CurrentFrameColor = parent.Working };
                    parent.Ordinary = active;
                }
                try
                {
                    if (internalBranch)
                    {
                        owner.InternalGraphInputForTests?.Invoke(item);
                        owner.CheckOrdinary(active);
                    }
                    var draw = description.DrawDescription;
                    if (branchProcessors.Length != 0)
                    {
                        owner.BeforeTransitionEffectsForTests?.Invoke(initial, image, parent.Scope.Context);
                    }

                    foreach (var pair in branchProcessors)
                    {
                        Check();
                        sequence.RequireCurrent();
                        pair.Processor.SetInput(image);
                        draw = pair.Processor.Update(description with
                        {
                            DrawDescription = draw
                        });
                        Check();
                        image = pair.Processor.Output;
                        sequence.RequireCurrent();
                    }
                    owner.CheckOrdinary(active);
                    if (active.Next != positions.Length || active.Loop is not null)
                    {
                        throw new InvalidOperationException("Transition omitted a declared effect execution.");
                    }

                    InputInterpretation = active.ColorState.InputInterpretation;
                    var drawing = TransitionCompositionConnection.ObserveDrawing(native);
                    image = owner.BeforeFinalDrawing(native, drawing, image, transitionBranch: true);
                    var succeeded = false;
                    try
                    {
                        drawing.SetInput(image);
                        drawing.Update(description with
                        {
                            DrawDescription = draw
                        });
                        succeeded = true;
                    }
                    finally { owner.FinalDrawingCompleted(native, succeeded); }
                    Check();
                    branchImage = drawing.Output.NativePointer;
                    if (branchImage == 0)
                    {
                        throw new InvalidOperationException("Transition branch final image absent.");
                    }
                }
                finally { parent.Ordinary = null; }
            }
            internal void RequireBranchFinal()
            {
                CheckSource();
                parent.Scope.RequireCurrent();
                if (Copy is null || Copy.Info.Frame != parent.Scope.Token.Frame || Copy.Info.Context != parent.Scope.Token.Context)
                {
                    throw new InvalidOperationException("Transition branch child copy differs from its worker.");
                }

                RequireBranchOutput();
            }
            internal void RequireJoinedBranchFinal()
            {
                if (!closed)
                {
                    throw new InvalidOperationException("Transition branch callback has not returned.");
                }

                RequireNativeSource();
                RequireBranchOutput();
            }
            private void RequireBranchOutput()
            {
                if (transition is null || imagePointer == 0 || branchImage == 0
                    || TransitionCompositionConnection.ObserveDrawing(native).Output.NativePointer != branchImage)
                {
                    throw new InvalidOperationException("Transition branch completed graph changed.");
                }

                TransitionCompositionConnection.RequireCrop(native, imagePointer);
                var actual = TransitionCompositionConnection.ObserveProcessors(native);
                if (actual.Count != branchProcessors.Length)
                {
                    throw new InvalidOperationException("Transition branch processors changed after completion.");
                }

                for (var i = 0; i < actual.Count; i++)
                {
                    if (!ReferenceEquals(actual[i].Effect, branchProcessors[i].Effect) || !ReferenceEquals(actual[i].Processor, branchProcessors[i].Processor))
                    {
                        throw new InvalidOperationException("Transition branch processor provenance changed.");
                    }
                }
            }
            public void Fault(Exception cause) => parent.Scope.Fault(cause);
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                if (thread != Environment.CurrentManagedThreadId || !ReferenceEquals(parent.Scene, this))
                {
                    throw new InvalidOperationException("Scene composition return changed thread/stack.");
                }

                closed = true;
                parent.Scene = null;
            }
        }
        private IStockLeafUpdateScope? BeginLeaf(object native)
        {
            if (correspondence.Current is null)
            {
                return null;
            }

            var call = RequireCall();
            var boundary = NativeStockLeafObservation.For(native);
            if (boundary.Item.GetValue(native) is not YukkuriMovieMaker.Project.Items.IVideoItem item || !call.Scope.ContainsItem(item))
            {
                throw new InvalidOperationException("Stock leaf Update is outside its containing native root.");
            }

            var generated = NativeStockLeafObservation.BeginGeneratedUpdate(native, boundary);
            if (!call.UpdatingLeaves.Add(native))
            {
                throw new InvalidOperationException("Stock leaf native Update reentered.");
            }

            foreach (var old in call.Leaves.Values)
            {
                old.Invalidate(native);
            }

            var leaf = new LeafCall(this, call, native, boundary, generated, call.ActiveLeaf);
            call.ActiveLeaf = leaf;
            return leaf;
        }

        private void UpdateSelectedSpectrum(IShapeSource wrapper, IAudioSpectrumSource source,
            TimelineItemSourceDescription description, float[] spectrum)
        {
            var leaf = current.Value?.ActiveLeaf;
            var before = leaf?.BeginSpectrumUpdate(wrapper, source) ?? default;
            source.Update(description, spectrum);
            if (before.Provider is not null)
            {
                leaf!.CompleteSpectrumUpdate(wrapper, source, before);
            }
        }
        private void ClosingLeaf(object native)
        {
            Image.CloseNative(native);
            // 標準の先読みが、ワーカーへこの AsyncLocal を引き継ぐ場合がある。
            // 末端入力の終了通知で CPU 側の情報は無効になるが、ワーカーにルートの評価権限は渡らない。
            if (current.Value is not { } call)
            {
                return;
            }

            foreach (var leaf in call.Leaves.Values)
            {
                leaf.Invalidate(native);
            }
        }
        private sealed class LeafCall(NativeTimelineCompositionConnection owner, TimelineUpdateScope call, object native,
            NativeStockLeafObservation.Boundary boundary, NativeStockLeafObservation.GeneratedUpdate generated,
            LeafCall? previous) : IStockLeafUpdateScope
        {
            private bool closed;
            private bool spectrumInvoked;
            private NativeStockLeafObservation.SpectrumPublication? spectrum;
            private FanFileBrushColor? fanColor;

            internal void PublishFanFileColor(FanFileBrushColor color)
            {
                if (closed || boundary.ShapeImage is null || fanColor is not null)
                {
                    throw new InvalidOperationException("The fan bitmap is outside its shape update.");
                }

                fanColor = color;
            }

            internal NativeStockLeafObservation.GeneratedUpdate BeginSpectrumUpdate(IShapeSource wrapper, IAudioSpectrumSource source)
            {
                if (boundary.ShapeImage is null || !ReferenceEquals(boundary.Source.GetValue(native), wrapper))
                {
                    return default;
                }

                if (spectrumInvoked)
                {
                    throw new InvalidOperationException("Native shape invoked its spectrum source more than once.");
                }

                call.Scope.RequireCurrent();
                spectrumInvoked = true;
                return NativeStockLeafObservation.BeginGeneratedSourceUpdate(source);
            }

            internal void CompleteSpectrumUpdate(IShapeSource wrapper, IAudioSpectrumSource source, NativeStockLeafObservation.GeneratedUpdate before)
            {
                call.Scope.RequireCurrent();
                spectrum = NativeStockLeafObservation.CompleteSpectrumUpdate(wrapper, source, before, call.HoldPublicFrame);
            }

            public void Complete()
            {
                if (closed || !ReferenceEquals(owner.RequireCall(), call))
                {
                    throw new InvalidOperationException("Stock leaf completion changed native root callback.");
                }

                var fanRevision = fanColor is null ? 0 : Interlocked.Increment(ref owner.fanRgbRevision);
                var observation = NativeStockLeafObservation.Capture(native, call.Scope, generated, spectrum, fanColor?.OutputColor,
                    fanRevision, fanColor?.DrawingEncoder is not null ? EncodeFanDrawing : null, call.HoldPublicFrame);
                if (observation is not null)
                {
                    call.Leaves[observation.Output] = observation;
                    owner.AfterStockLeafForTests?.Invoke(observation);
                }
            }

            private ID2D1Image EncodeFanDrawing(ID2D1Image drawing)
            {
                var scope = call.Scope;
                var node = DirectXWorkingGraphNode.Create(scope.Identity, scope.Context, fanColor!.DrawingEncoder!, drawing);
                call.OwnWorkingNode(node);
                var encoded = node.RetainImage();
                call.OwnGraphImage(encoded);
                return encoded;
            }
            public void Fault(Exception cause) => call.Scope.Fault(cause);
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                if (!ReferenceEquals(call.ActiveLeaf, this))
                {
                    throw new InvalidOperationException("Stock leaf Update returned out of order.");
                }

                closed = true;
                call.ActiveLeaf = previous;
                call.UpdatingLeaves.Remove(native);
            }
        }
        private void ObserveFrameBuffer(object native)
        {
            if (current.Value is null)
            {
                return;
            }

            var call = RequireCall();
            var scope = call.Scope;
            scope.RequireCurrent();
            SetWorkingFrameBufferBlack(call, native);
            if (call.Ordinary is not null || scope.Inputs.IsExecuting)
            {
                throw new InvalidOperationException("FrameBuffer requires an idle Working RGB composition callback.");
            }

            var output = FrameBufferInputConnection.ObserveOutput(native);
            var graph = output.Output;
            var interpretation = ManagedInputInterpretation.Merge(call.InputInterpretations.Values)
                .WithProjectBasis(scope.ProjectEffectColor);
            interpretation = interpretation.WithProcessingBasis(call.Working.Encoding, call.Working.Semantics).WithoutSourcePeak();
            call.ComposedInputs.Add(output, new FrameBufferInput(this, call, native, output, graph.NativePointer, interpretation));
        }
        private DirectXTransformOutputLease CaptureFrameBuffer(TimelineUpdateScope call, object native, ID2D1Image graph)
        {
            var copy = CaptureWorkingRgb(call, graph, null, native, intermediate: true);
            FrameBufferConnectionQueriesSkippedForTests++;
            call.Resources.Add(copy);
            call.FinalOutputs.Add(copy);
            return copy;
        }
        private sealed class FrameBufferInput(NativeTimelineCompositionConnection owner, TimelineUpdateScope call, object native, ISourceOutput output, nint graphPointer,
            ManagedInputInterpretation interpretation) : IComposedInput
        {
            private DirectXTransformOutputLease? copy;
            public DirectXTransformOutputLease? Copy => copy;
            internal void Materialize()
            {
                RequireForInput(output);
                copy ??= owner.CaptureFrameBuffer(call, native, output.Output);
            }
            public ManagedInputInterpretation InputInterpretation => interpretation;
            public void RequireForInput(ISourceOutput actual)
            {
                call.Scope.RequireCurrent();
                if (!ReferenceEquals(owner.RequireCall(), call) || !ReferenceEquals(actual, output) || !ReferenceEquals(FrameBufferInputConnection.ObserveOutput(native), actual)
                    || actual.Output.NativePointer != graphPointer || copy is not null && (copy.Info.Frame != call.Scope.Token.Frame || copy.Info.Context != call.Scope.Token.Context))
                {
                    throw new InvalidOperationException("FrameBuffer input provenance changed.");
                }
            }
        }
        private void ExecuteInput(object effected, ISourceOutput input, NativeEffectSequence sequence, Action<ISourceOutput> original)
        {
            var call = RequireCall();
            var scope = call.Scope;
            if (call.ItemCompositionRoot?.ObserveStaticComposite == true)
            {
                call.StaticImageInputCount++;
            }

            sequence.RequireCurrent();
            call.Leaves.TryGetValue(input, out var leaf);
            var facts = NativeSourceInputObservation.Capture(effected, scope, input, leaf, bitmapProvenance, call.GeneratedTexts);
            call.ComposedInputs.TryGetValue(input, out var nested);
            if (nested is SceneCall pending && pending.DirectChild is not null)
            {
                pending.RequireForInput(input);
                for (var position = 0; position < sequence.Entries.Count; position++)
                {
                    if (!SupportsDeferredCompositeEffect(sequence.Entries[position].Effect,
                        sequence.TryGetWarmProcessor(effected, position)))
                    {
                        throw new InvalidOperationException("Deferred composite effect sequence changed during Update.");
                    }
                }

                var actual = call.Working;
                var route = pending.DirectChild is null ? "queued-composite" : "direct-composite";
                var pendingColor = new EffectColorState(actual.Encoding, new(route, actual.Encoding, false, 0),
                    new([], route), call.ColorContext, actual.Semantics, pending.InputInterpretation);
                if (!ExecuteInternalGraph(call, effected, input, facts, sequence, actual, pendingColor, scope.Definitions, null, original,
                    useInputGraph: true, requireInputCurrent: () => pending.RequireForInput(input)))
                {
                    throw new InvalidOperationException("Deferred composite requires the native Working graph path.");
                }

                return;
            }
            if (nested is FrameBufferInput framebuffer)
            {
                framebuffer.RequireForInput(input);
                if (call.Working is { } meaning)
                {
                    var actual = new EffectColorDescription(meaning.Encoding, meaning.Pixels, meaning.Semantics, EffectSignalKind.Other) { RgbSemantics = meaning.RgbSemantics };
                    var interpretation = framebuffer.InputInterpretation;
                    var c = new EffectColorState(actual.Encoding, new("native-framebuffer-graph", actual.Encoding, false, 0), new([], "native-framebuffer-graph"), call.ColorContext, actual.Semantics, interpretation);
                    if (ExecuteInternalGraph(call, effected, input, facts, sequence, actual, c, scope.Definitions, null, original,
                        requireInputCurrent: () => framebuffer.RequireForInput(input), recordedAtDrawBoundary: true))
                    {
                        return;
                    }
                }
                framebuffer.Materialize();
            }
            var video = Video.Import(input, scope, out var videoInterpretation, out var videoActual,
                allowPlacementGraph: sequence.AppliesItemTransform && CanHandOffUpdateGraph(call));
            if (video is not null)
            {
                call.Resources.Add(video);
            }

            var image = Image.Import(leaf, scope, out var imageInterpretation, out var imageActual, out var imageStorage,
                allowPreparedPlacement: call.ItemCompositionRoot?.ObserveStaticComposite == true
                    && sequence.AppliesItemTransform && sequence.Entries.Count == 0);
            if (image is not null)
            {
                call.Resources.Add(image);
            }
            if (call.StaticImageInputCount == 1 && facts.Item is YukkuriMovieMaker.Project.Items.ImageItem
                && imageStorage is not null && sequence.AppliesItemTransform && sequence.Entries.Count == 0)
            {
                call.StaticWorkingImageStorage = host.Identities.Get(imageStorage);
            }

            var canonical = image ?? video ?? nested?.Copy;
            EffectColorDescription nativeActual;
            GpuEncodingProgram? program = null;
            RgbColorDescription? inputColor = null;
            DirectXColorEncodingFrameFactory? slot = null;
            var standardGeneratedBasis = false;
            var standardVideo = false;
            var placement = scope.ColorOperation.InputPlacement;
            var generated = canonical is null ? facts.GeneratedRgb : null;
            if (canonical is null)
            {
                var source = generated?.Color;
                // 画像を持つ透明の通知には色定義がない。照合済みの透明画素には既定の生成色を使う。
                var transparentText = generated is { IsEmpty: true } && facts.Item is YukkuriMovieMaker.Project.Items.TextItem;
                if (source is null && !transparentText)
                {
                    standardVideo = call.StandardVideoInputs is { } standardInputs && standardInputs.TryGetValue(input, out var standardItem) && ReferenceEquals(standardItem, facts.Item);
                    if (!facts.TrySelectStockSrgb(out var reason, assumeStandardVideo: standardVideo))
                    {
                        throw new NotSupportedException("Generated source color interpretation unavailable: " + reason);
                    }

                    standardGeneratedBasis = generated is null
                        && facts.Item is YukkuriMovieMaker.Project.Items.TextItem or YukkuriMovieMaker.Project.Items.VoiceItem or YukkuriMovieMaker.Project.Items.ShapeItem or YukkuriMovieMaker.Project.Items.TachieItem
                        && reason is not ("registered-color-managed-provider" or "configured-provider-descriptor");
                }

                var preparedColor = generatedInputColors.Prepare(source, placement.SdrWhiteNits);
                if (source is null)
                {
                    facts.RequireCurrent();
                }

                program = preparedColor.Program;
                inputColor = preparedColor.FrameColor;
                nativeActual = preparedColor.Actual;
            }
            else
            {
                nested?.RequireForInput(input);
                if ((imageActual ?? videoActual) is { } imported)
                {
                    nativeActual = imported;
                }
                else
                {
                    var header = canonical.Info;
                    var semantics = header.RgbSemantics
                        ?? throw new InvalidOperationException("The composed RGB input has no published color semantics.");
                    nativeActual = new(header.PixelEncoding, header.Encoding,
                        new(semantics.ReferenceKind, header.Encoding.ReferenceWhite, header.Encoding.NominalPeak),
                        EffectSignalKind.Other)
                    {
                        RgbSemantics = semantics,
                        FrozenColor = header.ColorOrNull
                    };
                }
            }
            var frame = scope.Token.Frame;
            var item = host.Identities.Get(facts.Item);
            var processor = host.Identities.Get(effected);
            var factory = host.Identities.Get(scope.Graphics);
            var binding = new BindingStamp(host.Generation, frame.Generation, host.Generation, scope.Identity.Stamp.DeviceGeneration, "ymm4-generated-input", 1);
            var effect = new EffectExecutionStamp(item.LocalId, processor.LocalId, factory.LocalId, frame.Generation, host.Generation, frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
            var positions = sequence.Entries.Count == 0 ? Array.Empty<int>() : Enumerable.Range(0, sequence.Entries.Count).ToArray();
            var inputInterpretation = image is not null ? imageInterpretation : video is not null ? videoInterpretation : nested is not null ? nested.InputInterpretation
                : generated?.Color is not null ? ManagedInputInterpretation.FromSource(new(item.ToString(), "generated",
                    nativeActual.Encoding, nativeActual.Semantics, nativeActual.Semantics.ReferenceWhiteNits))
                : EffectInputInterpretationFactory.FromProgram(item.ToString(), facts.Item is YukkuriMovieMaker.Project.Items.VideoItem ? "video" : facts.Item is YukkuriMovieMaker.Project.Items.ImageItem ? "image" : "generated", program!.Plan, placement, standardGeneratedBasis);
            inputInterpretation = inputInterpretation.WithProcessingBasis(nativeActual.Encoding, nativeActual.Semantics);
            var finalInterpretation = inputInterpretation;
            var effectDefinitions = scope.Definitions.WithItemSources(nativeActual.Definitions);
            var color = new EffectColorState(nativeActual.Encoding, new("native-rgb-input", nativeActual.Encoding, false, 0),
                new([], "native-rgb-input"), call.ColorContext, nativeActual.Semantics, inputInterpretation);
            // 入力と合成の間にエフェクトがない場合は、入力境界でタイムラインカラースペースに変換できる。
            // それ以外のソースやエフェクト列では、元の RGB を引き継ぐ。
            var stockWorking = standardVideo && canonical is null && positions.Length == 0 && nativeActual.RgbSemantics is not null ? call.Working : null;
            var composedInput = nested is SceneCall;
            var directSource = composedInput || image is not null || video is not null || canonical is null && standardGeneratedBasis && facts.CanDrawGeneratedInputDirectly;
            Action<ISourceOutput>? composedNative = composedInput ? actual => { BeforeCanonicalInputForTests?.Invoke(actual); nested!.RequireForInput(input); original(actual); }
            : null;
            if (!scope.IsSelectedItem && directSource
                && ExecuteInternalGraph(call, effected, input, facts, sequence, nativeActual, color, effectDefinitions, image ?? video ?? (composedInput ? nested!.Copy : null), composedInput ? composedNative! : original, useInputGraph: composedInput, requireInputCurrent: composedInput ? () => nested!.RequireForInput(input) : null,
                    staticImageStorage: image is not null && imageStorage is not null ? host.Identities.Get(imageStorage) : null))
            {
                RememberStaticImage();
                return;
            }
            if (video is { IsVideoPlacementGraph: true })
            {
                video = Video.Import(input, scope, out _, out _)
                    ?? throw new InvalidOperationException("Video placement fallback lost its input publication.");
                call.Resources.Add(video);
                canonical = image ?? video;
            }
            if (image is not null)
            {
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)image.Retain(), image.Use);
            }

            if (video is not null)
            {
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)video.Retain(), video.Use);
            }

            if (canonical is null)
            {
                slot = CreateSlot(call);
            }

            Action<ISourceOutput> invoke = actual => { facts.RequireCurrent(); nested?.RequireForInput(input); sequence.RequireCurrent(); if (nested is not null) { BeforeCanonicalInputForTests?.Invoke(actual); } original(actual); sequence.RequireCurrent(); nested?.RequireForInput(input); facts.RequireCurrent(); };
            Action<NativeSourceInputExecution.DecodedBorrow, ISourceOutput, Action<ISourceOutput>>? execute = (borrow, actual, native) =>
                {
                    var initial = borrow.RetainProducer();
                    DirectXTransformOutputLease upstream;
                    try
                    {
                        upstream = (DirectXTransformOutputLease)initial.TakeLease();
                    }
                    finally { initial.Dispose(); }
                    call.Resources.Add(upstream);
                    var active = new EffectSequenceState(facts, sequence, positions, upstream, borrow.Color, effected)
                    {
                        CurrentFrameColor = stockWorking is not null && borrow.Info.Stage == FrameStage.WorkingRgb ? stockWorking : nativeActual,
                        Definitions = effectDefinitions,
                    };
                    if (call.Ordinary is not null)
                    {
                        throw new InvalidOperationException("Native generated ordinary loop reentered.");
                    }

                    call.Ordinary = active;
                    try
                    {
                        sequence.RequireWarmAdmission(effected, processor => RequireProcessorAdmission(processor, call, effected, active.Devices));
                        if (standardGeneratedBasis)
                        {
                            BeforeGeneratedEffectsForTests?.Invoke(input, actual);
                        }

                        native(actual);
                        CheckOrdinary(active);
                        if (active.Next != positions.Length)
                        {
                            throw new InvalidOperationException("Native ordinary effect iteration omitted a declared processor.");
                        }

                        finalInterpretation = active.ColorState.InputInterpretation;
                        if (scope.IsSelectedItem)
                        {
                            RememberSelectedItemColor(call, active);
                        }
                    }
                    finally { call.Ordinary = null; }
                };
            var pollSubtitleInputOutsideD2DLock = standardGeneratedBasis
                && facts.Item is YukkuriMovieMaker.Project.Items.VoiceItem
                && frame.Domain == ExecutionDomain.Preview
                && call.ItemCompositionRoot?.NativeUsage == TimelineSourceUsage.Playing;
            if (canonical is null)
            {
                var preparation = new NativeSourceInputPreparation(program!, color, nativeActual, inputColor, stockWorking, PreferDrawing: CanUseRootUpdateGraphs(call))
                {
                    PollIdentityInputOutsideD2DLock = pollSubtitleInputOutsideD2DLock,
                    SnapshotSourcePixels = generated is not null,
                    ReadRgbDrawing = leaf?.RgbDrawing is not null ? leaf.ReadRgbDrawing : null,
                };
                scope.Inputs.Execute(input, binding, effect, preparation,
                    effectDefinitions, slot!, invoke, executeDecoded: execute, plans: workingPlans, programs: workingPrograms);
            }
            else
            {
                scope.Inputs.ExecuteCanonical(input, canonical, color, invoke, execute, useProducerImage: video is not null || image is not null || nested is FrameBufferInput);
            }

            call.InputInterpretations[effected] = finalInterpretation;
            RememberStaticImage();

            void RememberStaticImage()
            {
                if (call.StaticImageInputCount != 1 || facts.Item is not YukkuriMovieMaker.Project.Items.ImageItem imageItem
                    || leaf is null || !sequence.AppliesItemTransform || sequence.Entries.Count != 0)
                {
                    return;
                }

                if (imageStorage is null && !leaf.IsEmptyImage
                    && bitmapProvenance.GetInputKind(leaf.ImageProvider, leaf.Devices) == StockBitmapProvenance.InputKind.StandardCompleted)
                {
                    leaf.RequireCurrent();
                    imageStorage = leaf.ImageProvider.Output;
                }
                if (imageStorage is not null)
                {
                    call.StaticImage = ObserveStaticImage(imageItem, input, effected, item, call.StaticWorkingImageStorage ?? host.Identities.Get(imageStorage), nativeActual);
                }

                StaticCompositeSnapshotProbeForTests?.Invoke($"image:{imageItem.Layer}:{(call.StaticImage is not null ? "accepted" : imageStorage is null ? "storage" : "drawing")}");
            }
        }
        private void RequireProcessorAdmission(IVideoEffectProcessor processor, TimelineUpdateScope call, object nativeOwner, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext graphics)
        {
            if (processor is not OrdinaryEffectProcessorAdapter adapter || !adapter.BelongsTo(call.Scope.Source.Root, nativeOwner, graphics))
            {
                throw new NotSupportedException("Native effect processor is outside the admitted color-management graph.");
            }
        }
        private DirectXColorEncodingFrameFactory CreateSlot(TimelineUpdateScope call, ColorEncodingDirection? boundary = null)
        {
            var scope = call.Scope;
            var slot = new DirectXColorEncodingFrameFactory(scope.Identity, scope.Context, PipelineComposition.CreateFrameUseFactory(), (_, image) =>
            {
                using var shader = new ColorSpaceTransformShader(scope.ExecutionGraphics);
                shader.SetPassThrough(true);
                shader.SetInput(0, image, true);
                shader.SetInput(1, image, true);
                return shader.Output;
            });
            call.Slots.Add(slot);
            SlotCreatedForTests?.Invoke(slot, boundary);
            return slot;
        }
        private sealed class EffectSequenceState
        {
            internal readonly Action RequireFacts; internal readonly YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext Devices;
            internal readonly NativeEffectSequence Sequence; internal readonly int[] Positions;
            internal YukkuriMovieMaker.Project.Items.IItem? SourceItem
            {
                get; init;
            }
            internal bool StartsParentGroup(int position) => Sequence.StartsParentGroup(Positions[position], SourceItem);
            internal DirectXTransformOutputLease Producer; internal EffectColorState ColorState;
            internal EffectColorDescription? CurrentFrameColor;
            internal ProjectColorDefinitionSnapshot? Definitions;
            internal OrdinaryEffectNativeLoop? Loop, PreviousOrdinaryLoop;
            internal int Next, IslandEnd; internal bool Dispatching, CallingNative; internal EffectExecutionStamp CurrentStamp;
            internal ItemGraph? Graph;
            internal readonly object? NativeOwner;
            internal DirectXRgbPointChainRequest? RgbPointChain; internal int RgbPointChainEnd;
            internal EffectSequenceState(NativeSourceInputObservation facts, NativeEffectSequence sequence, int[] positions, DirectXTransformOutputLease producer, EffectColorState color, object? nativeOwner = null)
                : this(facts.RequireCurrent, facts.Devices, sequence, positions, producer, color, nativeOwner) { SourceItem = facts.Item; }
            internal EffectSequenceState(Action requireFacts, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices, NativeEffectSequence sequence, int[] positions, DirectXTransformOutputLease producer, EffectColorState color, object? nativeOwner = null)
            {
                RequireFacts = requireFacts;
                Devices = devices;
                Sequence = sequence;
                Positions = positions;
                Producer = producer;
                ColorState = color;
                NativeOwner = nativeOwner;
            }
        }
        private void CheckOrdinary(EffectSequenceState active)
        {
            var call = RequireCall();
            if (!ReferenceEquals(call.Ordinary, active))
            {
                throw new InvalidOperationException("Native ordinary source callback changed.");
            }

            active.RequireFacts();
            active.Sequence.RequireCurrent();
        }
        private readonly NativeEffectRoutePlanning effectRoutePlanning = new();

        private EffectFrameRouteSelection? PrepareEffectRoute(EffectSequenceState active, ManagedProcessorBinding first,
            ColorEncoding processing, ManagedEffectProcessingSemantics semantics)
        {
            if (!NativeEffectRoutePlanning.CanPlan(active.CurrentFrameColor, first))
            {
                return null;
            }

            var scope = RequireCall().Scope;
            return effectRoutePlanning.Prepare(new(active.Sequence, active.NativeOwner, active.Positions, active.Next, active.SourceItem,
                active.Producer.Info, active.CurrentFrameColor, active.ColorState, processing, semantics, scope.Definitions.View,
                scope.Settings.DefaultSdrWhiteNits), first, () => scope.ProjectEffectColor, () => CheckOrdinary(active), end => CanReceiveEncoded(active, end));
        }

        private bool CanReceiveEncoded(EffectSequenceState active, int next)
        {
            if (next >= active.Positions.Length)
            {
                return true;
            }
            // 初回の Update では、次の処理器が生成されるまで中核のラッパーが上流グラフを保持する。
            // DispatchManaged は実際に得た処理器の対応状況を確認する。
            // 未対応の参加側は SetInput を呼ぶ前に拒否する。
            if (active.CurrentFrameColor?.RgbSemantics is not null)
            {
                return true;
            }

            var position = active.Positions[next];
            if (active.Sequence.TryGetWarmProcessor(active.NativeOwner, position) is OrdinaryEffectProcessorAdapter { ManagedBinding: null })
            {
                return true;
            }

            var warm = active.Sequence.TryGetWarmManaged(active.NativeOwner, position);
            return warm is { Participant: IEffectFrameFormatParticipant } && (active.CurrentFrameColor?.RgbSemantics is null || SupportsNativeRgb(warm.Participant)) && warm.Ticket.IsCurrent
                && warm.Factory == host.Identities.Get(active.Devices);
        }
        private static bool SupportsNativeRgb(IManagedEffectParticipant participant)
        {
            if (participant is not IEffectFrameFormatParticipant || participant is not IRgbFrameCapability native)
            {
                return false;
            }

            var capability = native.RgbFrameCapabilities;
            return capability.ContractId == RgbFrameContract.ContractId && capability.Formats.Contains(PixelFormat.Rgba32Float) && capability.Precisions.Contains(DrawPrecision.Float32);
        }
        private ID2D1Image? UpgradeNativeRgb(EffectSequenceState active, EffectExecutionStamp effect)
        {
            if (active.CurrentFrameColor?.RgbSemantics is not null)
            {
                return null;
            }

            var call = RequireCall();
            var scope = call.Scope;
            var output = NativeSourceInputExecution.AdaptRgb(host.Frames, scope.Source, scope.Token, active.Producer, scope.Context, effect, active.ColorState,
                active.Definitions ?? scope.Definitions, CreateSlot(call, ColorEncodingDirection.Encode),
                plans: workingPlans,
                programs: workingPrograms);
            call.Resources.Add(output);
            host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)output.Retain(), output.Use);
            var meaning = new ManagedEffectProcessingSemantics(EffectReferenceKind.DisplayReferred, 100, output.Info.Encoding.NominalPeak);
            active.Producer = output;
            active.CurrentFrameColor = new(output.Info.PixelEncoding, output.Info.Encoding, meaning, EffectSignalKind.Other)
            {
                RgbSemantics = output.Info.RgbSemantics
            };
            active.ColorState = new(output.Info.PixelEncoding, active.ColorState.Content, active.ColorState.MappingHistory, active.ColorState.ContextGeneration, meaning,
                active.ColorState.InputInterpretation.WithProcessingBasis(output.Info.PixelEncoding, meaning));
            var owned = output.RetainNativeImage(scope.Context);
            call.Resources.Add(owned);
            return owned;
        }
        private NativeEffectUpdateResult DispatchOrdinary(OrdinaryProcessorBinding binding, ID2D1Image image, EffectDescription description, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native)
        {
            var call = RequireCall();
            var active = call.Ordinary ?? throw new InvalidOperationException("Native ordinary processor has no decoded source callback.");
            active.RequireFacts();
            if (active.Dispatching || active.Next >= active.Positions.Length)
            {
                throw new InvalidOperationException("Native ordinary processor repeated or reentered.");
            }

            var frame = call.Scope.Token.Frame;
            active.CurrentStamp = active.Sequence.BindOrdinary(active.Positions[active.Next], binding, host.Identities,
                frame.Generation, frame.Generation, call.ColorContext);
            if (binding.Factory != host.Identities.Get(active.Devices))
            {
                throw new InvalidOperationException("Native ordinary processor factory differs from its source devices.");
            }

            if (BeforeOrdinaryForTests is { } beforeOrdinary)
            {
                beforeOrdinary(binding);
                CheckOrdinary(active);
                active.CurrentStamp = binding.Execution(frame.Generation, frame.Generation, call.ColorContext);
            }
            active.Dispatching = true;
            try
            {
                if (active.Graph is { } graph)
                {
                    if (graph.ParentGroupBoundaries)
                    {
                        image = PrepareParentGroupInput(call, active, active.CurrentStamp, image);
                    }

                    return UpdateInternalGraph(call, active, image, description, native);
                }
                image = PrepareParentGroupInput(call, active, active.CurrentStamp, image);
                image = PrepareIccBoundary(call, active, image, toSrgb: true);
                if (active.Loop is null)
                {
                    image = UpgradeNativeRgb(active, active.CurrentStamp) ?? image;
                }

                if (active.Loop is null)
                {
                    var end = active.Next + 1;
                    // YMM4 は各行に到達した時点で初めて処理器を生成する。
                    // 処理器を判定できない行では借用を返す。RGB 出力は引き続きネイティブグラフを参照する。
                    while (end < active.Positions.Length && !active.StartsParentGroup(end)
                        && active.Sequence.TryGetWarmProcessor(active.NativeOwner, active.Positions[end])
                        is OrdinaryEffectProcessorAdapter { ManagedBinding: null })
                    {
                        end++;
                    }

                    active.IslandEnd = end;
                    var scope = call.Scope;
                    if (active.CurrentFrameColor?.RgbSemantics is null)
                    {
                        throw new InvalidOperationException("Ordinary native processing requires the current RGB description.");
                    }

                    active.Loop = new(host.Frames, scope.Source, scope.Token, scope.Identity, scope.Context, active.Producer, active.ColorState,
                        active.CurrentFrameColor, managedEffectUses, end - active.Next, _ => active.CurrentStamp, scope.RequireCurrent);
                    call.Loops.Add(active.Loop);
                    call.Resources.Add(active.Loop);
                }
                var result = active.Loop.Update(active.CurrentStamp, image, description, (input, actual) =>
                {
                    active.CallingNative = true;
                    try
                    {
                        return native(input, actual);
                    }
                    finally { active.CallingNative = false; }
                }, active.PreviousOrdinaryLoop);
                CheckOrdinary(active);
                active.Next++;
                if (active.Next == active.IslandEnd)
                {
                    var final = active.Loop.RetainFinalOutput();
                    call.Resources.Add(final);
                    AfterOrdinaryOutputForTests?.Invoke(final);
                    if (final.Info.PixelEncoding.IsCanonical && final.Info.Stage == FrameStage.CanonicalWorking)
                    {
                        call.FinalOutputs.Add(final);
                    }

                    active.Producer = final;
                    active.ColorState = active.Loop.Color;
                    active.CurrentFrameColor = active.Loop.Actual;
                    if ((call.ItemCompositionRoot ?? call).NativeUsage == TimelineSourceUsage.Playing && !call.Scope.IsSelectedItem)
                    {
                        active.PreviousOrdinaryLoop = active.Loop;
                    }

                    active.Loop = null;
                }
                return result;
            }
            finally { active.Dispatching = false; }
        }
        private NativeEffectUpdateResult DispatchManaged(ManagedProcessorBinding binding, ID2D1Image image, EffectDescription description, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native)
        {
            var call = RequireCall();
            var active = call.Ordinary ?? throw new InvalidOperationException("Managed native processor has no decoded source callback.");
            CheckOrdinary(active);
            if (active.Dispatching || active.Loop is not null || active.Next >= active.Positions.Length)
            {
                throw new InvalidOperationException("Managed native processor changed island order or reentered.");
            }

            active.PreviousOrdinaryLoop = null;
            active.Sequence.RequireBinding(active.Positions[active.Next], binding, host.Identities);
            if (binding.Factory != host.Identities.Get(active.Devices))
            {
                throw new InvalidOperationException("Managed native factory differs from its source devices.");
            }

            BeforeManagedForTests?.Invoke(binding);
            CheckOrdinary(active);
            var scope = call.Scope;
            var frame = scope.Token.Frame;
            var effect = binding.Execution(frame.Generation, frame.Generation, call.ColorContext);
            active.Dispatching = true;
            var rgbParticipant = (binding.Participant as VideoEffectParticipantBridge)?.PublicPointChain;
            try
            {
                if (!SupportsNativeRgb(binding.Participant))
                {
                    throw new NotSupportedException("RGB effect participant capability is required.");
                }

                if (active.Graph is { StaticEffects: not null } graph)
                {
                    graph.StaticEffects = null;
                    RetireStaticEffectSnapshot(active.NativeOwner!);
                }
                image = PrepareParentGroupInput(call, active, effect, image);
                if (binding.Participant is not TypedVideoEffectParticipant { AcceptsIcc: true }
                    && binding.Participant is not VideoEffectParticipantBridge { AcceptsIcc: true })
                {
                    image = PrepareIccBoundary(call, active, image, toSrgb: true);
                }

                if (active.Producer is { Info.IccColor: not null })
                {
                    rgbParticipant = null;
                }

                var pendingPointStage = active.Next < active.RgbPointChainEnd && active.RgbPointChain is { HasPending: true };
                if (!pendingPointStage && TryUpdateInternalManagedGraph(call, active, binding, image, description, native, out var graphResult))
                {
                    return graphResult;
                }
                // グラフ上で連結できるのは、前段が今回の完成済み画像を受理・登録した後だけ。
                if (active.Graph is { } pointGraph && (!pointGraph.CompletedCurrent || !pointGraph.CompletedStaged))
                {
                    rgbParticipant = null;
                }

                if (pendingPointStage && rgbParticipant is null)
                {
                    throw new InvalidOperationException("rgb-chain-point-stage-no-longer-admitted");
                }

                image = active.Graph is not null ? PrepareInternalManagedInput(call, active, image) : UpgradeNativeRgb(active, effect) ?? image;
                var producer = active.Producer ?? throw new InvalidOperationException("Managed effect input frame is unavailable.");
                if (rgbParticipant is not null && (active.RgbPointChain is null || active.Next >= active.RgbPointChainEnd)
                    && !DirectXRgbPointChainSession.FitsRetentionBudget(producer.Info.Storage, 2, binding.Frames.RgbStorageBudgetForChain, scope.Identity.MemoryBudget))
                {
                    rgbParticipant = null;
                }

                if (rgbParticipant is not null)
                {
                    if (active.RgbPointChain is null || active.Next >= active.RgbPointChainEnd)
                    {
                        var start = active.Next;
                        var first = active.Sequence.Entries[active.Positions[start]];
                        var members = new List<(ManagedProcessorBinding Binding, IDirectXRgbPointChainParticipant Participant)>();
                        for (var i = start; i < active.Positions.Length && members.Count < 3; i++)
                        {
                            var row = active.Sequence.Entries[active.Positions[i]];
                            if (i > start && active.StartsParentGroup(i))
                            {
                                break;
                            }

                            if (!ReferenceEquals(row.TimeSource, first.TimeSource) || row.GroupIndex != first.GroupIndex || row.GroupCount != first.GroupCount)
                            {
                                break;
                            }

                            var warm = active.Sequence.TryGetWarmManaged(active.NativeOwner, active.Positions[i]);
                            if (warm is null || warm.Participant is not VideoEffectParticipantBridge { PublicPointChain: { } nextParticipant }
                                || !SupportsNativeRgb(warm.Participant)
                                || warm.Factory != binding.Factory || !warm.Ticket.IsCurrent || i == start && !ReferenceEquals(warm, binding))
                            {
                                break;
                            }

                            members.Add((warm, nextParticipant));
                        }
                        if (members.Count >= 2)
                        {
                            void CheckRgbMembership()
                            {
                                CheckOrdinary(active);
                                for (var i = 0; i < members.Count; i++)
                                {
                                    if (!members[i].Binding.Ticket.IsCurrent
                                    || !ReferenceEquals(active.Sequence.TryGetWarmManaged(active.NativeOwner, active.Positions[start + i]), members[i].Binding))
                                    {
                                        throw new InvalidOperationException("rgb-chain-warm-processor-changed");
                                    }
                                }
                            }
                            active.RgbPointChain = new(members.Select(b => b.Participant).ToArray(),
                                members[0].Binding.Frames.RgbStorageBudgetForChain, description.Usage, CheckRgbMembership);
                            active.RgbPointChainEnd = start + members.Count;
                            call.Resources.Add(active.RgbPointChain);
                        }
                    }
                    if (active.RgbPointChain is not null && active.Next < active.RgbPointChainEnd)
                    {
                        if (rgbParticipant.RgbPointChain is not null)
                        {
                            throw new InvalidOperationException("rgb-chain-participant-already-claimed");
                        }

                        rgbParticipant.RgbPointChain = active.RgbPointChain;
                    }
                }
                // 合成を開始したときに、今回の設定と定義から確定したタイムラインカラースペースを使う。
                var working = call.Working;
                var route = producer.Info.IccColor is null
                    ? PrepareEffectRoute(active, binding, working.Encoding, working.Semantics)
                    : null;
                var managed = ManagedNativeEffectExecution.Execute(host.Frames, scope.Source, scope.Token, scope.Identity, scope.Context, producer, image,
                    effect, active.ColorState, working.Encoding, working.Semantics, active.Definitions ?? scope.Definitions,
                    binding.Participant, description, native, managedEffectUses, () => CheckOrdinary(active), scope.RequireCurrent, scope.Settings.DefaultSdrWhiteNits, scope.ProjectEffectColor, binding.Frames,
                    preserveRepresentations: true, canonicalize: false, inputColor: active.CurrentFrameColor, route: route, preview: call.PreviewEffectInputs);
                call.Resources.Add(managed);
                call.Managed.Add(managed);
                CheckOrdinary(active);
                var final = (DirectXTransformOutputLease)managed.Output.Retain();
                call.Resources.Add(final);
                if (final.Info.PixelEncoding.IsCanonical && final.Info.Stage == FrameStage.CanonicalWorking)
                {
                    call.FinalOutputs.Add(final);
                }

                active.Producer = final;
                active.ColorState = managed.Color;
                active.CurrentFrameColor = managed.Actual;
                if (managed.Actual is { Definitions.Count: > 0 } published)
                {
                    active.Definitions = (active.Definitions ?? scope.Definitions).WithItemSources(published.Definitions);
                }

                active.Next++;
                if (final.Info.IccColor is not null)
                {
                    active.Graph = null;
                }
                else if (active.Graph is not null)
                {
                    AcceptInternalManagedOutput(call, active, final, managed.Native.Image);
                }

                if (active.RgbPointChain is { HasPending: false })
                {
                    active.RgbPointChain = null;
                }

                return managed.Native;
            }
            finally { if (rgbParticipant is not null) { rgbParticipant.RgbPointChain = null; } active.Dispatching = false; }
        }
        private void PublishRoot(NativeTimelineRootScopeConnection.Scope scope)
        {
            var call = RequireCall();
            if (!ReferenceEquals(call.Scope, scope))
            {
                throw new InvalidOperationException("Native completed root changed callback.");
            }

            if (scope.IsItem)
            {
                PublishItem(call);
                return;
            }
            if (scope.IsSelectedItem)
            {
                PublishSelectedItem(call);
                return;
            }
            // 同期描画へ渡すグラフには更新の完了点が必要。スナップショット経路は実体化の完了点を共有する。
            var publishNativeGraph = CanPublishWriterGraph(call);
            var brush = call.Parent?.SceneBrush;
            using var producer = publishNativeGraph ? DirectXCompletionMarker.Acquire(scope.Identity, scope.Context) : null;
            var seed = producer ?? call.Loops.FirstOrDefault()?.CompletionMarkerForTests ?? call.Managed.FirstOrDefault()?.CompletionMarkerForTests;
            var submission = seed?.BeginSubmissionBatch(scope.Token.Context);
            Exception? primary = null;
            try
            {
                CompletionProbeForTests?.Invoke("batch-created", seed);
                foreach (var loop in call.Loops)
                {
                    loop.EnqueueNativeCompletion(submission);
                    CompletionProbeForTests?.Invoke("ordinary-enqueued", null);
                }
                foreach (var managed in call.Managed)
                {
                    managed.EnqueueNativeCompletion(submission);
                    CompletionProbeForTests?.Invoke("managed-enqueued", null);
                }
                var graph = output.GetValue(scope.Native) as ID2D1Image ?? throw new InvalidOperationException("Completed native root graph absent.");
                scope.RequireCurrent();
                DirectXTransformOutputLease? captured = null;
                var deferredComposite = false;
                if (!publishNativeGraph)
                {
                    // 必須の不変キャプチャーが、GPU キューを実際に使う。
                    // キャプチャー完了まで全 Update 利用側を保持し、その後に既存の完了マーカーをポーリングする。
                    // 発行だけを目的とした追加のキュー操作は行わない。
                    submission?.Submit();
                    deferredComposite = brush is null ? TryConnectDirectCompositeChild(call, graph) : TryConnectDirectSceneBrush(call, graph, brush);
                    if (!deferredComposite)
                    {
                        if (brush is null && CanUseRootUpdateGraphs(call) && call.NativeUsage == TimelineSourceUsage.Playing
                            && NativeOutput is { } standardOutput)
                        {
                            call.DeferStandardOutput = standardOutput.TryTakeDeferral(scope.Native, scope.Token.Frame,
                                scope.Token.Context, scope.Context.NativePointer);
                        }
                        captured = brush is null ? CaptureOrReuseStaticComposite(call, graph, call.DeferStandardOutput == true)
                            : CaptureWorkingRgb(call, graph, null, scope.Native, readTarget: brush.Target);
                        call.Resources.Add(captured);
                        if (!captured.IsQueuedRoot)
                        {
                            call.GraphUpdateCompleted = true;
                            ReleaseItemGraphs(call);
                        }
                        RootTailQueriesSkippedForTests++;
                        CompletionProbeForTests?.Invoke(captured.IsQueuedRoot ? "capture-queued" : "capture-completed", null);
                    }
                }
                else
                {
                    if (producer!.Enqueue(scope.Token.Context, submission) != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Completed root producer rejected.");
                    }

                    submission!.Submit();
                    CompletionProbeForTests?.Invoke("tail-enqueued", producer);
                    var timer = Stopwatch.StartNew();
                    CompositeFrameStatus status;
                    while ((status = producer.Poll(scope.Token.Context)) == CompositeFrameStatus.Busy)
                    {
                        if (timer.Elapsed > TimeSpan.FromSeconds(10))
                        {
                            throw new TimeoutException("Completed native root query pending.");
                        }

                        Thread.Yield();
                    }
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Completed native root producer failed: " + status, producer.Failure);
                    }

                    call.GraphUpdateCompleted = true;
                    CompletionProbeForTests?.Invoke("tail-completed", producer);
                }
                foreach (var loop in call.Loops)
                {
                    CompletionProbeForTests?.Invoke("ordinary-poll", loop.CompletionMarkerForTests);
                    loop.CompleteNativeUpdate();
                }
                foreach (var managed in call.Managed)
                {
                    CompletionProbeForTests?.Invoke("managed-poll", managed.CompletionMarkerForTests);
                    managed.CompleteNativeUpdate();
                }
                scope.RequireCurrent();
                if (deferredComposite)
                {
                    return;
                }

                if (brush is not null)
                {
                    brush.Complete(scope, captured!, call.Working);
                }
                else
                {
                    PublishWorking(call, graph, producer, publishNativeGraph, captured);
                }

                if (publishNativeGraph || captured is { IsQueuedRoot: true })
                {
                    PreserveItemGraphs(call, captured is { IsQueuedRoot: true } ? captured : null);
                    call.GraphUpdateCompleted = true;
                }
            }
            catch (Exception failure) { primary = failure; throw; }
            finally
            {
                var failures = new List<Exception>();
                try
                {
                    submission?.Dispose();
                }
                catch (Exception cleanup) { failures.Add(cleanup); }
                try
                {
                    producer?.DisposeImagePreparation();
                }
                catch (Exception cleanup) { failures.Add(cleanup); }
                if (failures.Count != 0)
                {
                    if (primary is not null)
                    {
                        failures.Insert(0, primary);
                    }

                    throw new AggregateException("Root completion and submission cleanup failed.", failures);
                }
            }
        }
        private sealed class TimelineUpdateScope(NativeTimelineCompositionConnection owner, NativeTimelineRootScopeConnection.Scope scope, long colorContext, IDisposable nativeUse, TimelineUpdateScope? parent = null, TimelineUpdateScope? itemRestore = null) : INativeRootUpdateScope, ISourceReadParent
        {
            HostObjectId ISourceReadParent.Root => scope.Source.Root;
            HostObjectId ISourceReadParent.Source => scope.Source.Source;
            bool ISourceReadParent.CanReadScene => scope.IsItem || scope.IsSelectedItem;
            void ISourceReadParent.RequireCurrent() => scope.RequireCurrent();

            internal NativeTimelineRootScopeConnection.Scope Scope => scope;
            private readonly (ColorEncodingPlan Plan, EffectColorDescription Color) working = owner.ResolveTimelineColorSpace(scope);
            internal EffectColorDescription Working => working.Color;
            private System.Numerics.Vector3? workingBlack;
            internal System.Numerics.Vector3 WorkingBlack => workingBlack ??= ColorEncodingBlackLevel.Resolve(working.Plan);
            internal readonly List<DirectXTransformOutputLease> WorkingInputs = [];
            internal readonly List<DirectXTransformOutputLease> WorkingGraphInputs = [];
            internal EffectColorDescription? SelectedReadColor;
            internal void OwnWorkingNode(DirectXWorkingGraphNode owned)
            {
                try
                {
                    (graphResources ??= new()).Add(owned);
                }
                catch { owned.Dispose(); throw; }
            }
            internal void OwnGraphBundle(NativeWorkingGraphResources owned)
            {
                try
                {
                    (graphResources ??= new()).Add(owned);
                }
                catch (Exception primary) { try { owned.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
            }
            internal void OwnGraphImage(ID2D1Image owned)
            {
                try
                {
                    (graphResources ??= new()).AddImage(owned);
                }
                catch { owned.Dispose(); throw; }
            }
            internal void OwnGraphInput(DirectXTransformOutputLease owned)
            {
                try
                {
                    (graphResources ??= new()).AddInput(owned);
                }
                catch { owned.Dispose(); throw; }
            }
            internal void OwnOriginalImage(DirectXCompletedOriginalImage owned)
            {
                try
                {
                    (graphResources ??= new()).AddOriginalImage(owned);
                }
                catch { owned.Dispose(); throw; }
            }
            internal void HoldPublicFrame(YMM4ColorManagementPlugin.Rendering.DirectX.FrameLease frame)
            {
                Scope.RequireCurrent();
                var hold = frame.RetainForDrawingDevice(Scope.Graphics.DeviceContext);
                try
                {
                    (graphResources ??= new()).AddPublicFrame(hold);
                    InternalGraphUsed = true;
                }
                catch { hold.Dispose(); throw; }
            }

            internal void OwnBrushVideo(NativeBitmapBrushVideoFrame owned)
            {
                (graphResources ??= new()).AddBrushVideo(owned);
                InternalGraphUsed = true;
            }
            internal readonly List<FramePublicationMutationGuard> ItemGraphGuards = [];
            internal readonly List<DirectCompositeUse> DirectCompositeUses = [];
            internal TimeSpan NativePosition
            {
                get; init;
            }
            internal TimelineSourceUsage NativeUsage
            {
                get; init;
            }
            internal ItemReceipt? CompletedItem;
            internal IDisposable? ItemLoop;
            internal bool GraphUpdateCompleted;
            internal bool? DeferStandardOutput;
            internal TimelineUpdateScope? ItemCompositionRoot
            {
                get; init;
            }
            internal bool CanRecordNativePreviewGraph
            {
                get; init;
            }
            internal EffectPreviewInputBatch? PreviewEffectInputs
            {
                get; init;
            }
            internal object? ItemResource
            {
                get; init;
            }
            internal bool InternalGraphUsed;
            internal bool ObserveStaticComposite;
            internal int StaticImageInputCount;
            internal HostObjectId? StaticWorkingImageStorage;
            internal StaticImageKey? StaticImage;
            internal StaticImageKey[]? StaticImages;
            internal void ProbeInternalCleanup(DirectXCompletionMarker marker) => owner.CompletionProbeForTests?.Invoke("internal-cleanup-enqueued", marker);
            private NativeWorkingGraphResources? graphResources;
            internal NativeWorkingGraphResources? RetainGraphResources() => graphResources?.Retain();
            internal void OwnGraphEffect(ID2D1Effect owned)
            {
                try
                {
                    (graphResources ??= new()).Add(owned);
                }
                catch (Exception failure) { try { owned.Dispose(); } catch (Exception cleanup) { throw new AggregateException(failure, cleanup); } throw; }
            }
            internal DirectXTransformOutputLease? WorkingBackground;
            private readonly RenderingControls previousControls = scope.Context.RenderingControls;
            private readonly RenderingControls? previousNativeControls = scope.Context.NativePointer == scope.NativeContext.NativePointer
                ? null : scope.NativeContext.RenderingControls;
            internal void EnterWorkingPrecision()
            {
                if (previousControls.BufferPrecision != BufferPrecision.PerChannel32Float)
                {
                    scope.Context.RenderingControls = new RenderingControls { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = previousControls.TileSize };
                }

                if (previousNativeControls is { BufferPrecision: not BufferPrecision.PerChannel32Float } nativeControls)
                {
                    scope.NativeContext.RenderingControls = new RenderingControls { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = nativeControls.TileSize };
                }
            }
            internal TimelineUpdateScope? Parent => parent; internal SceneCall? Scene; internal TransitionCall? Transition;
            internal SceneBrushRead? SceneBrush;
            internal readonly Dictionary<object, ManagedInputInterpretation> InputInterpretations = new(ReferenceEqualityComparer.Instance);
            internal readonly Dictionary<ISourceOutput, IComposedInput> ComposedInputs = new(ReferenceEqualityComparer.Instance);
            // 中核で発行する、確定済みの色スナップショットの識別子。
            // ネイティブデバイスの世代とパイプラインの操作・フレーム番号とは独立している。
            internal long ColorContext { get; } = colorContext;
            internal readonly List<DirectXColorEncodingFrameFactory> Slots = [];
            internal readonly List<IDisposable> Resources = [];
            internal readonly List<OrdinaryEffectNativeLoop> Loops = [];
            internal readonly List<ManagedNativeEffectExecution> Managed = [];
            internal readonly System.Collections.Concurrent.ConcurrentDictionary<ISourceOutput, NativeStockLeafObservation> Leaves = new(ReferenceEqualityComparer.Instance);
            internal Dictionary<YukkuriMovieMaker.Project.Items.TextItem, NativeGeneratedTextObservation>? GeneratedTexts;
            internal Dictionary<ISourceOutput, YukkuriMovieMaker.Project.Items.VideoItem>? StandardVideoInputs;
            internal readonly HashSet<object> UpdatingLeaves = new(ReferenceEqualityComparer.Instance);
            internal LeafCall? ActiveLeaf;
            internal readonly List<DirectXTransformOutputLease> FinalOutputs = [];
            internal EffectSequenceState? Ordinary;
            private bool closed, completed;
            public void Complete()
            {
                scope.Complete();
                completed = true;
                if (parent is null && !scope.IsItem && PreviewEffectInputs is { } preview)
                {
                    var hasInputs = preview.HasInputs;
                    if (!hasInputs && !owner.publishedEffectInputs.TryGetValue(scope.Native, out _))
                    {
                        return;
                    }

                    scope.Token.RegisterRetirementParticipant(success =>
                    {
                        if (!success)
                        {
                            return;
                        }

                        if (hasInputs)
                        {
                            owner.publishedEffectInputs.GetValue(scope.Native, static _ => new()).Publish(preview);
                        }
                        else if (owner.publishedEffectInputs.TryGetValue(scope.Native, out var previous))
                        {
                            previous.Publish(preview);
                        }
                    });
                }
            }
            internal Exception? NativeFailure;
            public void Fault(Exception cause)
            {
                NativeFailure ??= cause;
                scope.Fault(cause);
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                Exception? failure = null;
                try
                {
                    CloseUpdate();
                }
                catch (Exception error) { failure = error; throw; }
                finally
                {
                    // 出力の発行や返却に失敗した場合も、次の処理へ終了済みの更新を残さない。
                    closed = true;
                    owner.current.Value = scope.IsItem ? itemRestore : parent;
                    try
                    {
                        nativeUse.Dispose();
                    }
                    catch (Exception cleanup) when (failure is not null) { throw new AggregateException(failure, cleanup); }
                }
            }

            private void CloseUpdate()
            {
                var errors = new List<Exception>();
                try
                {
                    ItemLoop?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                if (UpdatingLeaves.Count != 0 || Scene is not null || Transition is not null || SceneBrush is not null)
                {
                    throw new InvalidOperationException("Native root cannot close while its stock leaf or composition callback is active.");
                }

                if (!completed)
                {
                    Exception? consumerFailure = null;
                    if (InternalGraphUsed)
                    {
                        try
                        {
                            CompleteInternalCommands(this);
                        }
                        catch (Exception error) { consumerFailure = error; errors.Add(error); }
                    }

                    if (consumerFailure is not null)
                    {
                        try
                        {
                            graphResources?.Isolate();
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                        owner.ProtectNativeMutation(scope, consumerFailure);
                    }
                    foreach (var loop in Loops)
                    {
                        try
                        {
                            loop.CompleteNativeUpdateForCleanup();
                        }
                        catch (Exception error) { errors.Add(error); }
                    }

                    foreach (var managed in Managed)
                    {
                        try
                        {
                            managed.CompleteNativeUpdateForCleanup();
                        }
                        catch (Exception error) { errors.Add(error); }
                    }

                    if (errors.Count != 0)
                    {
                        scope.Fault(errors[0]);
                    }
                }
                try
                {
                    scope.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                foreach (var resource in Resources.AsEnumerable().Reverse())
                {
                    try
                    {
                        resource.Dispose();
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                try
                {
                    graphResources?.Dispose();
                }
                catch (Exception error) { errors.Add(error); }
                foreach (var slot in Slots)
                {
                    owner.ReturnAfterOutput(slot, scope.Source.Root);
                }

                var activeControls = scope.Context.RenderingControls;
                if (activeControls.BufferPrecision != previousControls.BufferPrecision || !activeControls.TileSize.Equals(previousControls.TileSize))
                {
                    scope.Context.RenderingControls = previousControls;
                }

                if (previousNativeControls is { } nativeControls)
                {
                    var activeNativeControls = scope.NativeContext.RenderingControls;
                    if (activeNativeControls.BufferPrecision != nativeControls.BufferPrecision || !activeNativeControls.TileSize.Equals(nativeControls.TileSize))
                    {
                        scope.NativeContext.RenderingControls = nativeControls;
                    }
                }
                if (ItemGraphGuards.Count != 0 || DirectCompositeUses.Count != 0)
                {
                    if (GraphUpdateCompleted)
                    {
                        try
                        {
                            owner.ReleaseItemGraphs(this);
                        }
                        catch (Exception error) { errors.Add(error); }
                    }
                    else
                    {
                        owner.IsolateItemGraphs(this);
                        errors.Add(new InvalidOperationException("Root graph evaluation did not close normally."));
                    }
                }
                if (errors.Count == 0 && completed && !scope.IsNested && !scope.IsItem && !scope.IsSelectedItem)
                {
                    try
                    {
                        owner.RegisterReaderRoot(scope.Native, scope.Token, scope.Canvas);
                        if (scope.Token.Frame.Domain == ExecutionDomain.Preview && owner.NativeOutput is { } output)
                        {
                            var canDefer = DeferStandardOutput ?? output.TryTakeDeferral(scope.Native, scope.Token.Frame,
                                scope.Token.Context, scope.Context.NativePointer);
                            var drawOwnsUpdate = NativePreviewUpdateBoundary.Owns(owner.host.Generation, scope.Native);
                            if ((drawOwnsUpdate || canDefer && NativeUsage == TimelineSourceUsage.Playing)
                                && owner.GetRequestedSource(scope.Native) is null)
                            {
                                output.Defer(scope.Native, scope.Token.Frame, scope.Canvas, scope.Token.Context);
                            }
                            else
                            {
                                output.Publish(scope.Native, scope.Token.Frame, scope.Canvas, scope.Identity, scope.Context);
                            }
                        }
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (errors.Count != 0)
                {
                    bool retainedGraph;
                    lock (owner.gate)
                    {
                        retainedGraph = owner.itemGraphEvaluations.ContainsKey(scope.Native);
                    }

                    if (!GraphUpdateCompleted || retainedGraph)
                    {
                        owner.ProtectNativeMutation(scope, new AggregateException(errors));
                    }

                    scope.Fault(errors[0]);
                    owner.host.Graphics!.TrackRoot(scope.Source.Root, Task.FromException(new AggregateException(errors)));
                    owner.RecordFailure(new AggregateException("Generated root callback return failed.", errors));
                    throw new AggregateException(errors);
                }
            }
        }
        private void RegisterReaderRoot(object native, FrameExecutionToken token, TimelineFrameBounds canvas)
        {
            lock (gate)
            {
                if (closing || closedSources.TryGetValue(native, out _))
                {
                    return;
                }

                canvases.Remove(native);
                canvases.Add(native, new(token.Frame, canvas));
                if (token.Frame.Domain != ExecutionDomain.Preview)
                {
                    return; // 書き出しでは対象のキャンバスだけが必要。プレビューのリーダーや Pump は登録しない。
                }

                if (readers.TryGetValue(native, out _))
                {
                    return;
                }

                var weak = new WeakReference<object>(native);
                var status = host.CompositeFrames!.TryRegisterRoot(token.Frame.Source, () => weak.TryGetTarget(out var exact) && requestUpdate(exact), out var registration);
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("Completed native root reader registration failed: " + status);
                }

                try
                {
                    AfterReaderRegistrationForTests?.Invoke(native);
                    if (closing || closedSources.TryGetValue(native, out _))
                    {
                        registration!.Dispose();
                        return;
                    }
                    readers.Add(native, registration!);
                }
                catch (Exception error) { try { registration!.Dispose(); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
            }
        }
        private CompositeFrameStatus PumpCpuReads(object native)
        {
            lock (gate)
            {
                if (closing)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }
            }

            if (!readers.TryGetValue(native, out var reader))
            {
                return CompositeFrameStatus.Unavailable;
            }

            var status = host.CompositeFrames!.TryGetCurrentFrame(host.Identities.Get(native), out var info);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            return reader.PumpBeforeDraw(info!.Info.Context);
        }
        internal bool AllowsNativeOutput(object native)
        {
            if (!admission.HasParticipated(native))
            {
                return true;
            }

            if (current.Value is not { } call || !ReferenceEquals(call.Scope.Native, native))
            {
                return false;
            }

            call.Scope.RequireCurrent();
            return true;
        }
        internal bool TryGetCanvas(object native, FrameStamp frame, out TimelineFrameBounds bounds)
        {
            lock (gate)
            {
                if (!closing && canvases.TryGetValue(native, out var value) && value.Frame == frame)
                {
                    bounds = value.Bounds;
                    return true;
                }
                bounds = default;
                return false;
            }
        }
        private void CloseSource(object native)
        {
            try
            {
                CloseSourceCore(native);
            }
            catch (Exception failure) when (failure is not NativeRootDisposalDeferredException)
            {
                RootItemEvaluation? retainedGraph;
                lock (gate)
                {
                    itemGraphEvaluations.TryGetValue(native, out retainedGraph);
                }

                if (retainedGraph is not null)
                {
                    ProtectItemGraphDisposal(native, failure);
                    host.Frames.CloseSource(retainedGraph.Source);
                }
                throw;
            }
        }
        private void CloseSourceCore(object native)
        {
            ICompositeFrameRootRegistration? reader;
            lock (gate)
            {
                if (directCompositeOwners.ContainsKey(native))
                {
                    throw new NativeRootDisposalDeferredException();
                }

                closedSources.GetValue(native, _ => new());
                admission.Close(native);
                canvases.Remove(native);
                readers.TryGetValue(native, out reader);
            }
            var errors = new List<Exception>();
            try
            {
                CompletePreviousQueuedRoot(native);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                NativeOutput?.ForgetDeferral(native);
                NativeOutput?.Retire(native);
                RetireStaticCompositeSnapshot(native, includeRoot: true);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                RetireStaticEffectSnapshots(native);
            }
            catch (Exception error) { errors.Add(error); }
            if (reader is not null)
            {
                try
                {
                    reader.Dispose();
                    lock (gate)
                    {
                        readers.Remove(native);
                    }
                }
                catch (Exception error) { errors.Add(error); }
            }
            var drained = host.Frames.DrainNativePreviewUpdates(host.Identities.Get(native));
            if (drained != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Native root graph cannot close before its real consumers retire: " + drained);
            }

            var proofs = new List<Task>();
            try
            {
                Image.CloseRoot(native);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                proofs.Add(correspondence.CloseSource(native));
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
            }
            catch (Exception error) { errors.Add(error); }
            lock (gate)
            {
                sourceClosures.GetValue(native, _ => Task.WhenAll(proofs));
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Native root reader/source close failed.", errors);
            }
        }
        private void SourceDisposed(object native, Exception? failure)
        {
            Task source;
            lock (gate)
            {
                source = sourceClosures.TryGetValue(native, out var proof) ? proof : Task.CompletedTask;
                sourceClosures.Remove(native);
            }
            if (failure is not null)
            {
                source = Task.WhenAll(source, Task.FromException(failure));
            }

            Track(host.Graphics!.CloseRootAfter(host.Identities.Get(native), source));
        }
        private void Track(Task proof)
        {
            lock (gate)
            {
                retirements.Add(proof); // 受付済みのコールバックの後片付けは、新規受付を閉じた後に完了することがある。
            }

            _ = ObserveRetirement(proof);
        }
        private void ReturnAfterOutput(DirectXColorEncodingFrameFactory slot, HostObjectId root)
        {
            var proof = ReturnSlotAsync(slot, slot.OutputCleanupCompletion);
            host.Graphics!.TrackRoot(root, proof);
            Track(proof);
        }
        private async Task ReturnSlotAsync(DirectXColorEncodingFrameFactory slot, Task safeOutputReturn)
        {
            try
            {
                await safeOutputReturn.ConfigureAwait(false);
                slot.Dispose();
                await slot.Completion.ConfigureAwait(false);
            }
            catch
            {
                lock (gate)
                {
                    failedSlots.Add(slot);
                }

                throw;
            }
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
        private async Task ObserveProcessor(OrdinaryEffectProcessorAdapter processor, IVideoEffectProcessor raw)
        {
            try
            {
                await processor.CpuClosure.ConfigureAwait(false);
                FinalDrawingDisposed(processor);
                lock (gate)
                {
                    processors.Remove(processor);
                    processorReservations.Remove(raw);
                }
            }
            catch (Exception error) { RecordFailure(processor.CpuClosure.Exception ?? error); }
        }
        private void RecordFailure(Exception error)
        {
            lock (gate)
            {
                failures.Add(error);
            }

            lock (retentionGate)
            {
                retained.Add(this);
            }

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
        internal Task StopRootUpdates() => roots.StopUpdates();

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
            }
            lock (workingPrograms)
            {
                preparedWorkingGraphProgram = null;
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
