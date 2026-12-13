using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using System.Diagnostics;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal long InternalGraphInputsForTests, InternalGraphUpdatesForTests;
        internal Action<FrameStamp, EffectColorState, FrameBounds>? AfterInternalGraphForTests;
        internal Action<YukkuriMovieMaker.Project.Items.IVideoItem>? InternalGraphInputForTests;
        internal Action<FrameBounds, bool>? BeforeInternalDrawingForTests;
        internal long StaticWorkingNodeReusesForTests;
        internal Action<FrameStamp, IItem, ID2D1DeviceContext, ID2D1Image, ID2D1Image>? ParentGroupBoundaryForTests;

        private enum WorkingPlanStatus
        {
            Supported,
            Pending,
            Unsupported
        }

        // 現在のコールバックのメタデータだけを持つ。IColorFrame や完了済み画像は別に管理する。
        // 処理器は SDK、ネイティブ入力と完了済み入力は TimelineUpdateScope とルートが所有する。
        private sealed class ItemGraph : IDisposable
        {
            internal ID2D1Image Image;

            internal GpuEncodingProgram? WorkingProgram;
            internal bool CompletedCurrent;
            internal WorkingPlanStatus WorkingStatus = WorkingPlanStatus.Supported;
            internal bool ParentGroupBoundaries;
            internal StaticEffectPlan? StaticEffects;
            internal StaticParentEffectProof? StaticParentEffects;
            internal ItemGraph(ID2D1Image image, GpuEncodingProgram? program)
            {
                Image = image.QueryInterface<ID2D1Image>();
                WorkingProgram = program;
            }
            internal void Replace(ID2D1Image image)
            {
                var next = image.QueryInterface<ID2D1Image>();
                var old = Image;
                Image = next;
                old.Dispose();
            }
            internal FrameBounds ReadBounds(ID2D1DeviceContext context)
            {
                var native = context.GetImageLocalBounds(Image);
                var bounds = new FrameBounds(native.Left, native.Top, native.Right, native.Bottom);
                if (FrameRasterGeometry.IsEmpty(bounds))
                {
                    return default;
                }

                if (!bounds.IsValid)
                {
                    throw new InvalidOperationException("Internal graph bounds are invalid");
                }

                return bounds;
            }
            public void Dispose() => Image.Dispose();
        }
        private bool TryInternalProgram(TimelineUpdateScope call, NativeEffectSequence sequence, EffectColorDescription actual, ProjectColorDefinitionSnapshot definitions,
            out GpuEncodingProgram? program)
        {
            program = null;
            if (!CanUseInternalGraph(call))
            {
                return false;
            }

            sequence.RequireCurrent();
            return TryInternalWorkingProgram(call, actual, definitions, out program);
        }

        private bool TryInternalWorkingProgram(TimelineUpdateScope call, EffectColorDescription actual,
            ProjectColorDefinitionSnapshot definitions, out GpuEncodingProgram? program)
        {
            program = null;
            var working = call.Working;
            if (actual.RgbSemantics is not { Luminance: RgbLuminanceState.Absolute } meaning)
            {
                return false;
            }

            if (actual.Encoding.Equals(working.Encoding) && actual.Pixels == working.Pixels && meaning == working.RgbSemantics)
            {
                return true;
            }

            lock (workingPlans)
            {
                if (actual.Encoding.Definition is null || working.Encoding.Definition is null
                    || !workingPlans.MatchesRgb(definitions.View, actual.Encoding, actual.Pixels, meaning, false))
                {
                    return false;
                }

                var before = workingPlans.Compile(definitions.View, actual.Encoding.Definition, actual.Encoding.Parameters);
                var after = workingPlans.Compile(definitions.View, working.Encoding.Definition, working.Encoding.Parameters, true);
                program = workingPrograms.Get(before, after, working.Pixels, false, null);
                return program is not null && ColorEncodingConversionProgram.CanDraw(program);
            }
        }
        private sealed record InternalGraphPlan(GpuEncodingProgram? Program, bool ParentGroupBoundaries, int FirstParentGroup = -1);

        private bool ExecuteInternalGraph(TimelineUpdateScope call, object nativeOwner, ISourceOutput input, NativeSourceInputObservation facts, NativeEffectSequence sequence,
            EffectColorDescription actual, EffectColorState color, ProjectColorDefinitionSnapshot definitions, DirectXTransformOutputLease? completed,
            Action<ISourceOutput> original, bool useInputGraph = false, Action? requireInputCurrent = null,
            HostObjectId? staticImageStorage = null, bool directComposite = false)
        {
            if (completed?.Info.IccColor is not null)
            {
                return false;
            }

            var firstGroupStart = -1;
            for (var position = 0; position < sequence.Entries.Count; position++)
            {
                if (sequence.StartsParentGroup(position, facts.Item))
                {
                    firstGroupStart = position;
                    break;
                }
            }
            // 子シーン内で非合成グループまで連結すると、後続の縮小で補間結果が変わる。
            // 書き出しではグループに渡す直前に入力を確定する。
            if (firstGroupStart >= 0 && (!sequence.AppliesItemTransform || !CanHandOffUpdateGraph(call)
                || call.Scope.Token.Frame.Domain == ExecutionDomain.Export && call.ItemCompositionRoot?.Parent?.Scene?.IsSceneItem == true))
            {
                return false;
            }

            if (!TryInternalProgram(call, sequence, actual, definitions, out var program))
            {
                return false;
            }

            // 入力がすでに Working 色なら、親境界の最初の処理器へ FP32 の入力を直接渡せる。
            // 動画の整数配置も、現在のアイテムが固定ノードの変更権を持つときは同じ精度で評価できる。
            if (firstGroupStart >= 0 && program is null && !directComposite &&
                (firstGroupStart != 0 || useInputGraph
                 || completed?.Info is not { PixelFormat: PixelFormat.Rgba32Float, Precision: DrawPrecision.Float32 }
                 || (completed.IsUpdateGraph || completed.IsVideoPlacementGraph)
                    && !(completed.IsVideoPlacementGraph && CanMutateFixedItemGraph(call))))
            {
                return false;
            }

            ExecutePlannedInternalGraph(call, nativeOwner, input, facts, sequence, actual, color, definitions, completed,
                original, new(program, firstGroupStart >= 0, firstGroupStart), useInputGraph, requireInputCurrent, staticImageStorage);
            return true;
        }

        private void ExecutePlannedInternalGraph(TimelineUpdateScope call, object nativeOwner, ISourceOutput input,
            NativeSourceInputObservation facts, NativeEffectSequence sequence, EffectColorDescription actual,
            EffectColorState color, ProjectColorDefinitionSnapshot definitions, DirectXTransformOutputLease? completed,
            Action<ISourceOutput> original, InternalGraphPlan plan, bool useInputGraph, Action? requireInputCurrent,
            HostObjectId? staticImageStorage = null, ColorImageInfo? sourcePublication = null)
        {
            var scope = call.Scope;
            void Check()
            {
                scope.RequireCurrent();
                facts.RequireCurrent();
                requireInputCurrent?.Invoke();
                sequence.RequireCurrent();
            }
            Check();
            using var sourceImage = useInputGraph
                ? input.Output.QueryInterface<ID2D1Image>()
                : TryPrepareFixedVideoPlacement(call, nativeOwner, sequence, completed)
                    ?? completed?.RetainNativeImage(scope.Context) ?? input.Output.QueryInterface<ID2D1Image>();
            var active = BeginInternalGraph(call, nativeOwner, sequence, Enumerable.Range(0, sequence.Entries.Count).ToArray(), completed, color, actual, definitions,
                sourceImage, plan.Program, facts.RequireCurrent, facts.Devices, !useInputGraph && completed is { IsUpdateGraph: false, IsVideoPlacementGraph: false },
                sourceItem: plan.ParentGroupBoundaries ? facts.Item : null);
            var graph = active.Graph!;
            if (sourcePublication is { } publication)
            {
                active.PublicImageInfo = publication;
                if (publication.Color is RgbFrameColor)
                {
                    graph.WorkingStatus = WorkingPlanStatus.Pending;
                }
                else
                {
                    active.CurrentFrameColor = null;
                    graph.WorkingStatus = WorkingPlanStatus.Unsupported;
                }
            }

            graph.StaticEffects = staticImageStorage is { } storage && facts.Item is ImageItem item
                ? PlanStaticEffects(call, sequence, item, storage, actual)
                : null;
            if (plan.FirstParentGroup >= 0 && StaticParentEffectSnapshotProbeForTests is { } observePlan)
            {
                observePlan($"source:{staticImageStorage is not null}:{graph.CompletedCurrent}:{graph.StaticEffects?.Steps.Length ?? 0}/{plan.FirstParentGroup}");
            }
            if (scope.Token.Frame.Domain == ExecutionDomain.Preview && staticImageStorage is { } immutableStorage && graph.CompletedCurrent && facts.Item is ImageItem
                && plan.FirstParentGroup >= 0)
            {
                graph.StaticParentEffects = PlanStaticParentEffects(sequence, plan.FirstParentGroup, immutableStorage, actual,
                    graph.StaticEffects);
                if (graph.StaticParentEffects is not null)
                {
                    StaticParentEffectSnapshotProbeForTests?.Invoke("plan");
                }
                if (graph.StaticParentEffects is not null && HasStaticParentEffectSnapshot(nativeOwner))
                {
                    // 最終出力を準備または保持している間は、子の途中に別の記憶面を作らない。
                    graph.StaticEffects = null;
                }
            }
            if (graph.StaticEffects is null && graph.StaticParentEffects is null)
            {
                RetireStaticEffectSnapshot(nativeOwner);
            }

            graph.ParentGroupBoundaries = plan.ParentGroupBoundaries;
            try
            {
                InternalGraphInputForTests?.Invoke(facts.Item);
                NativeSourceInputExecution.WithNativeGraph(input, sourceImage, Check, original);
                if (plan.FirstParentGroup >= 0 && StaticParentEffectSnapshotProbeForTests is { } observeReturn)
                {
                    observeReturn($"return:{active.Next}:{graph.StaticParentEffects is not null}");
                }
                CheckOrdinary(active);
                if (active.Next != active.Positions.Length)
                {
                    throw new InvalidOperationException("Internal graph omitted a native processor");
                }

                call.InputInterpretations[nativeOwner] = active.ColorState.InputInterpretation;
                if (sourcePublication is not null && scope.IsSelectedItem)
                {
                    RememberSelectedItemColor(call, active);
                }
            }
            finally { call.Ordinary = null; }
        }

        private ID2D1Image? TryPrepareFixedVideoPlacement(TimelineUpdateScope call, object nativeOwner,
            NativeEffectSequence sequence, DirectXTransformOutputLease? completed)
        {
            if (completed is not { IsVideoPlacementGraph: true } || !CanMutateFixedItemGraph(call)
                || sequence.TryGetWarmProcessor(nativeOwner, 0) is not { } reader)
            {
                return null;
            }

            using var bitmap = completed.RetainVideoPlacementBitmap(call.Scope.Context, out var transform);
            return bitmap is null ? null : GetDrawingInputHold(reader).PrepareVideoPlacementInput(call, bitmap, transform);
        }

        // バッチの前に前回の描画を退役し、親チェーン全体で独立読取りを除外済み。
        // 合成ルートを持たない Transition の枝には固定ノードの変更権を渡さない。
        private static bool CanMutateFixedItemGraph(TimelineUpdateScope call) =>
            call.Scope.IsItem && call.CanRecordUpdateGraph && call.ItemCompositionRoot is not null;

        // 一時停止中の Preview でも、アイテム内で閉じる描画は従来どおり利用できる。
        private bool CanUseInternalGraph(TimelineUpdateScope call) =>
            call.Scope.Token.Frame.Domain == ExecutionDomain.Preview || CanHandOffUpdateGraph(call);

        // Writer の受付はルートのスレッドで決め、並列アイテムはバッチの判定を引き継ぐ。
        private bool CanHandOffUpdateGraph(TimelineUpdateScope call)
        {
            if (call.Scope.IsSelectedItem)
            {
                return false;
            }
            if (call.Scope.IsItem)
            {
                return call.CanRecordUpdateGraph;
            }
            if (call.Scope.IsNested)
            {
                return call.Parent is { CanRecordUpdateGraph: true, ItemCompositionRoot: { } outer } parent
                    && call.NativeUsage == outer.NativeUsage
                    && !SelectedItemReadConnection.IsFrameBufferInputSource(call.Scope.Native)
                    && SharesCompositionUpdate(call.Scope, parent.Scope);
            }

            return !SelectedItemReadConnection.IsFrameBufferInputSource(call.Scope.Native)
                && GetRequestedSource(call.Scope.Native) is null
                && (call.NativeUsage == TimelineSourceUsage.Playing || CanPublishWriterGraph(call));
        }

        private static bool SharesCompositionUpdate(NativeTimelineRootScopeConnection.Scope child, NativeTimelineRootScopeConnection.Scope parent) =>
            ReferenceEquals(child.Parent, parent) && child.Token.Frame == parent.Token.Frame
            && child.Token.Context == parent.Token.Context && ReferenceEquals(child.Identity, parent.Identity)
            && child.Context.NativePointer == parent.Context.NativePointer;
        private ID2D1Image PrepareParentGroupGraphInput(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image input,
            OrdinaryEffectProcessorAdapter reader)
        {
            var graph = active.Graph!;
            if (graph.Image.NativePointer != input.NativePointer || graph.WorkingStatus != WorkingPlanStatus.Supported)
            {
                throw new InvalidOperationException("Parent group drawing input changed before its reader.");
            }

            var scope = call.Scope;
            if (graph.StaticParentEffects is { } proof)
            {
                proof.Boundaries[active.Next] = graph.WorkingProgram;
            }
            if (graph.WorkingProgram is { } program)
            {
                var node = CreateParentGroupNode(call, active, program, input, reader);
                call.OwnGraphDependency(node);

                // 描画が終わるまで、入力と変換ノードの両方を現在のフレームで保持する。
                using var converted = node.RetainImage();
                graph.Replace(converted);
                graph.CompletedCurrent = false;
                graph.WorkingProgram = null;
            }

            SetParentGroupWorkingColor(active, call.Working);
            if (ParentGroupBoundaryForTests is { } observe)
            {
                observe(scope.Token.Frame, active.SourceItem!, scope.Context, input, graph.Image);
            }

            CheckOrdinary(active);
            return graph.Image;
        }

        private DirectXWorkingGraphNode CreateParentGroupNode(TimelineUpdateScope call, EffectSequenceState active,
            GpuEncodingProgram program, ID2D1Image input, OrdinaryEffectProcessorAdapter reader)
        {
            var scope = call.Scope;
            // YMM4 が今回呼んだ処理器に変換ノードを結び付け、前回の描画完了後に入力を差し替える。
            return GetDrawingInputHold(reader).CreateNode(scope.Identity, scope.Context, program, input,
                host.Identities.Get(reader), parentBoundary: true,
                mutationSource: CanMutateFixedItemGraph(call) ? scope.Source : null);
        }

        private EffectSequenceState BeginInternalGraph(TimelineUpdateScope call, object nativeOwner, NativeEffectSequence sequence, int[] positions,
            DirectXTransformOutputLease? completed, EffectColorState color, EffectColorDescription actual, ProjectColorDefinitionSnapshot definitions,
            ID2D1Image sourceImage, GpuEncodingProgram? program, Action requireFacts, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices,
            bool completedCurrent, IItem? sourceItem = null)
        {
            var graph = new ItemGraph(sourceImage, program) { CompletedCurrent = completedCurrent };
            call.Resources.Add(graph);
            if (completed is not null)
            {
                call.OwnGraphDependency((DirectXTransformOutputLease)completed.Retain());
            }

            call.InternalGraphUsed = true;
            var active = new EffectSequenceState(requireFacts, devices, sequence, positions, completed!, color, nativeOwner)
            {
                CurrentFrameColor = actual,
                Definitions = definitions,
                Graph = graph,
                SourceItem = sourceItem
            };
            if (call.Ordinary is not null)
            {
                throw new InvalidOperationException("Internal native graph reentered");
            }

            call.Ordinary = active;
            Interlocked.Increment(ref InternalGraphInputsForTests);
            return active;
        }
        private bool TryBeginInternalBranch(TimelineUpdateScope call, object nativeOwner, NativeEffectSequence sequence, int[] positions, DirectXTransformOutputLease completed,
            EffectColorState color, EffectColorDescription actual, ID2D1Image graph, Action requireFacts, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices, out EffectSequenceState? active)
        {
            active = null;
            if (!TryInternalProgram(call, sequence, actual, call.Scope.Definitions, out var program))
            {
                return false;
            }

            requireFacts();
            sequence.RequireCurrent();
            active = BeginInternalGraph(call, nativeOwner, sequence, positions, completed, color, actual, call.Scope.Definitions, graph, program, requireFacts, devices,
                completedCurrent: true);
            return true;
        }
        private NativeEffectUpdateResult UpdateInternalGraph(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image image, EffectDescription description,
            Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native, OrdinaryEffectProcessorAdapter reader)
        {
            var graph = active.Graph!;
            if (graph.Image.NativePointer != image.NativePointer)
            {
                throw new InvalidOperationException("Internal native graph adjacency changed");
            }

            if (graph.StaticEffects is { } plan && !plan.Observe(active.Positions[active.Next], description.DrawDescription))
            {
                graph.StaticEffects = null;
                RetireStaticEffectSnapshot(active.NativeOwner!);
            }
            var position = active.Positions[active.Next];
            if (graph.StaticParentEffects is { } parentProof && !parentProof.Prefix.Observe(position, description.DrawDescription))
            {
                StaticParentEffectSnapshotProbeForTests?.Invoke("ordinary:input");
                InvalidateStaticParentEffects(active);
            }
            active.CallingNative = true;
            NativeEffectUpdateResult result;
            try
            {
                result = native(image, description);
            }
            finally { active.CallingNative = false; }
            CheckOrdinary(active);
            if (graph.StaticEffects is { } candidate)
            {
                if (!candidate.Observe(position, result.Description, output: true))
                {
                    graph.StaticEffects = null;
                    RetireStaticEffectSnapshot(active.NativeOwner!);
                }
                else if (position == candidate.Last)
                {
                    graph.StaticEffects = null;
                    var previous = result.Image;
                    result = ReuseStaticEffectOutput(call, active, candidate, result);
                    if (graph.StaticParentEffects is { } proof && !ReferenceEquals(previous, result.Image))
                    {
                        proof.UsedPrefixSnapshot = true;
                    }
                }
            }
            if (graph.StaticParentEffects is { } parent)
            {
                if (position > parent.Prefix.Last)
                {
                    ObserveStaticParentPlacement(active, parent, position, reader, image, description.DrawDescription, result);
                }
                else if (!parent.Prefix.Observe(position, result.Description, output: true))
                {
                    StaticParentEffectSnapshotProbeForTests?.Invoke("ordinary:output");
                    InvalidateStaticParentEffects(active);
                }
            }
            var color = OrdinaryEffectColorTransition.Advance(active.ColorState, active.CurrentStamp);
            if (active.PublicImageInfo is { } publicImage)
            {
                // 標準処理器は画素と範囲だけを返すため、上流のラスタ条件や輝度ピークは確定できない。
                active.PublicImageInfo = publicImage with
                {
                    Alpha = AlphaMode.Premultiplied, SourceDpi = null, Precision = null, ToneOutputPeakNits = null, ReferencePeakNits = null
                };
                color = new(color.ProcessingEncoding, color.Content, color.MappingHistory, color.ContextGeneration,
                    color.ProcessingSemantics, color.InputInterpretation.WithoutSourcePeak()
                        .WithReferencePeak(null, ManagedInputBasisOrigin.Unknown));
            }

            PublishLiveEffectOutput(active, result, color);
            Interlocked.Increment(ref InternalGraphUpdatesForTests);
            AfterInternalGraphForTests?.Invoke(call.Scope.Token.Frame, active.ColorState, graph.ReadBounds(call.Scope.Context));
            return result;
        }

        private static void PublishLiveEffectOutput(EffectSequenceState active, NativeEffectUpdateResult result, EffectColorState color)
        {
            var graph = active.Graph!;
            // 同じ画像の参照でも、Update により画素が変化することがある。
            // その場合は所有中の参照を維持し、以前に完了した画素は必ず無効にする。
            if (graph.Image.NativePointer != result.Image.NativePointer)
            {
                graph.Replace(result.Image);
            }

            graph.CompletedCurrent = false;
            active.ColorState = color;
            active.Next++;
        }

        private ID2D1Image PrepareInternalDrawing(TimelineUpdateScope call, EffectSequenceState active, IVideoEffectProcessor drawing, bool transitionBranch = false)
        {
            var graph = active.Graph!;
            DrawingInputHold hold;
            var probe = BeforeInternalDrawingForTests;
            var bounds = probe is not null ? graph.ReadBounds(call.Scope.Context) : default;
            probe?.Invoke(bounds, transitionBranch);
            CheckOrdinary(active);
            lock (gate)
            {
                if (!drawingInputs.TryGetValue(drawing, out hold!))
                {
                    hold = new(this);
                    drawingInputs.Add(drawing, hold);
                    drawingHolds.Add(hold);
                }
                pendingDrawingInputs.Remove(active.NativeOwner!);
                pendingDrawingInputs.Add(active.NativeOwner!, hold);
            }
            ID2D1Image? image = null;
            NativeWorkingGraphResources? dependencies = null;
            try
            {
                call.OwnGraphDependency(graph.Image.QueryInterface<ID2D1Image>());
                DirectXWorkingGraphNode? node = null;
                if (graph.WorkingProgram is { } program)
                {
                    var storage = active.Sequence.Entries.Count == 0 ? call.StaticWorkingImageStorage : null;
                    // この不変な入力は、ノードの作成時に Drawing の範囲検証を通過している。
                    // 診断用の観測では引き続き範囲を読む。
                    if (probe is null)
                    {
                        node = hold.TryReuseNode(call.Scope.Identity, call.Scope.Context, program, graph.Image, storage);
                    }

                    if (node is null)
                    {
                        if (probe is null)
                        {
                            bounds = graph.ReadBounds(call.Scope.Context);
                        }

                        if (!FrameRasterGeometry.IsEmpty(bounds))
                        {
                            node = hold.CreateNode(call.Scope.Identity, call.Scope.Context, program, graph.Image, storage);
                        }
                    }
                }
                if (node is not null)
                {
                    call.OwnGraphDependency(node);
                    image = node.RetainImage();
                    BeforeWorkingGraphForTests?.Invoke();
                }
                else
                {
                    hold.ClearReusableNode();
                    image = graph.Image.QueryInterface<ID2D1Image>();
                }
                if (graph.StaticParentEffects is not null)
                {
                    var snapshot = ReuseStaticParentEffect(call, active, image);
                    if (!ReferenceEquals(snapshot, image))
                    {
                        var previous = image;
                        image = snapshot.QueryInterface<ID2D1Image>();
                        previous.Dispose();
                    }
                }
                dependencies = call.RetainGraphResources()!;
                var transferredImage = image;
                var transferredDependencies = dependencies;
                image = null;
                dependencies = null;
                return hold.PrepareInternal(transferredImage, transferredDependencies);
            }
            finally { try { image?.Dispose(); } finally { dependencies?.Dispose(); } }
        }
        private static void CompleteInternalCommands(TimelineUpdateScope call)
        {
            using var marker = DirectXCompletionMarker.Acquire(call.Scope.Identity, call.Scope.Context);
            if (marker.Enqueue(call.Scope.Token.Context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Internal graph cleanup query rejected");
            }

            call.ProbeInternalCleanup(marker);
            var timer = Stopwatch.StartNew();
            CompositeFrameStatus status;
            while ((status = marker.Poll(call.Scope.Token.Context)) == CompositeFrameStatus.Busy)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("Internal graph cleanup");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Internal graph cleanup completion unknown");
            }
        }
    }
}
