using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using System.Diagnostics;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.Integration.VideoEffects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal long InternalGraphInputsForTests, InternalGraphUpdatesForTests, InternalGraphCapturesForTests, InternalGraphManagedForTests;
        internal long InternalCstGraphUpdatesForTests;
        internal Action<DirectXTransformOutputLease, ID2D1DeviceContext>? AfterInternalManagedForTests;
        internal Action<string>? InternalCaptureProbeForTests;
        internal Action<FrameStamp, EffectColorState, FrameBounds>? AfterInternalGraphForTests;
        internal Action<YukkuriMovieMaker.Project.Items.IVideoItem>? InternalGraphInputForTests;
        internal Action<FrameBounds, bool>? BeforeInternalDrawingForTests;
        internal long StaticWorkingNodeReusesForTests;
        internal Action<FrameStamp, IItem, ID2D1DeviceContext, ID2D1Image, ID2D1Image>? ParentGroupBoundaryForTests;

        private long parentGroupNodeReuses;
        internal long ParentGroupNodeReusesForTests => Interlocked.Read(ref parentGroupNodeReuses);
        // 現在のコールバックのメタデータだけを持つ。IColorFrame や完了済み画像は別に管理する。
        // 処理器は SDK、ネイティブ入力と完了済み入力は TimelineUpdateScope とルートが所有する。
        private sealed class ItemGraph : IDisposable
        {
            internal ID2D1Image Image;

            internal GpuEncodingProgram? WorkingProgram;
            internal bool CompletedCurrent, CompletedStaged;
            internal bool WorkingSupported = true;
            internal bool ManagedGraphAllowed;
            internal bool ParentGroupBoundaries;
            internal StaticEffectPlan? StaticEffects;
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
            out GpuEncodingProgram? program, object nativeOwner, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices)
        {
            program = null;
            if (call.Scope.Token.Frame.Domain != ExecutionDomain.Preview)
            {
                return false;
            }

            sequence.RequireCurrent();
            // カラーマネジメントを明示するエフェクトは、初回の Update で完了済み入力を要求できる。
            // 通常は現在の入力から始める。YMM4 が反復中にカラーマネジメントアダプターを接続した場合は、
            // DispatchManaged が実際の切替点で処理する。
            for (var i = 0; i < sequence.Entries.Count; i++)
            {
                var processor = sequence.TryGetWarmProcessor(nativeOwner, i);
                if (processor is null)
                {
                    var effect = sequence.Entries[i].Effect;
                    if (SelectedVideoEffectAdapter.RequiresCompletedInputForFirstUpdate(effect))
                    {
                        return false;
                    }

                    continue;
                }
                if (processor.ManagedBinding is not { } binding)
                {
                    continue;
                }

                if (!binding.Ticket.IsCurrent || binding.Participant is not IColorFrameEffectParticipant
                    || binding.Factory != host.Identities.Get(devices))
                {
                    return false;
                }

                var supported = SupportsNativeRgb(binding.Participant);
                sequence.RequireCurrent();
                if (!supported || !binding.Ticket.IsCurrent)
                {
                    return false;
                }
            }
            return TryInternalWorkingProgram(call, actual, definitions, out program);
        }
        private bool TryInternalWorkingProgram(TimelineUpdateScope call, EffectColorDescription actual, ProjectColorDefinitionSnapshot definitions, out GpuEncodingProgram? program)
        {
            program = null;
            var working = call.Working;
            if (call.Scope.Token.Frame.Domain != ExecutionDomain.Preview
                || actual.RgbSemantics is not { Luminance: RgbLuminanceState.Absolute } meaning)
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
        private bool ExecuteInternalGraph(TimelineUpdateScope call, object nativeOwner, ISourceOutput input, NativeSourceInputObservation facts, NativeEffectSequence sequence,
            EffectColorDescription actual, EffectColorState color, ProjectColorDefinitionSnapshot definitions, DirectXTransformOutputLease? completed,
            Action<ISourceOutput> original, bool useInputGraph = false, Action? requireInputCurrent = null,
            HostObjectId? staticImageStorage = null, bool recordedAtDrawBoundary = false)
        {
            if (completed?.Info.IccColor is not null)
            {
                return false;
            }

            var firstGroupStart = -1;
            var lastGroupStart = -1;
            for (var position = 0; position < sequence.Entries.Count; position++)
            {
                if (!sequence.StartsParentGroup(position, facts.Item))
                {
                    continue;
                }

                if (firstGroupStart < 0)
                {
                    firstGroupStart = position;
                }

                lastGroupStart = position;
            }
            if (lastGroupStart >= 0 &&
                (!sequence.AppliesItemTransform || call.ItemCompositionRoot?.NativeUsage != TimelineSourceUsage.Playing ||
                 !SupportsParentGroupReaders(sequence, nativeOwner, lastGroupStart)))
            {
                return false;
            }

            if (!TryInternalProgram(call, sequence, actual, definitions, out var program, nativeOwner, facts.Devices))
            {
                return false;
            }

            if (lastGroupStart >= 0 && program is null &&
                (firstGroupStart != 0 || useInputGraph || completed is not { IsUpdateGraph: false, IsVideoPlacementGraph: false } ||
                 completed.Info.PixelFormat != PixelFormat.Rgba32Float || completed.Info.Precision != DrawPrecision.Float32))
            {
                return false;
            }

            var scope = call.Scope;
            void Check()
            {
                scope.RequireCurrent();
                facts.RequireCurrent();
                requireInputCurrent?.Invoke();
                sequence.RequireCurrent();
            }
            Check();
            using var sourceImage = useInputGraph ? input.Output.QueryInterface<ID2D1Image>() : completed?.RetainNativeImage(scope.Context) ?? input.Output.QueryInterface<ID2D1Image>();
            var active = BeginInternalGraph(call, nativeOwner, sequence, Enumerable.Range(0, sequence.Entries.Count).ToArray(), completed, color, actual, definitions,
                sourceImage, program, facts.RequireCurrent, facts.Devices, !useInputGraph && completed is { IsUpdateGraph: false, IsVideoPlacementGraph: false },
                sourceItem: lastGroupStart >= 0 ? facts.Item : null);
            var graph = active.Graph!;
            graph.StaticEffects = staticImageStorage is { } storage && facts.Item is ImageItem item
                ? PlanStaticEffects(call, sequence, item, storage, actual)
                : null;
            if (graph.StaticEffects is null)
            {
                RetireStaticEffectSnapshot(nativeOwner);
            }

            graph.ParentGroupBoundaries = lastGroupStart >= 0;
            graph.ManagedGraphAllowed = sequence.AppliesItemTransform &&
                CanHandOffUpdateGraph(call, recordedAtDrawBoundary: recordedAtDrawBoundary);
            try
            {
                sequence.RequireWarmAdmission(nativeOwner, p => RequireProcessorAdmission(p, call, nativeOwner, active.Devices));
                InternalGraphInputForTests?.Invoke(facts.Item);
                Check();
                NativeSourceInputExecution.WithNativeGraph(input, sourceImage, Check, original);
                CheckOrdinary(active);
                if (active.Next != active.Positions.Length)
                {
                    throw new InvalidOperationException("Internal graph omitted a native processor");
                }

                call.InputInterpretations[nativeOwner] = active.ColorState.InputInterpretation;
                return true;
            }
            finally { call.Ordinary = null; }
        }

        // 受け渡し先が同じプレビュー更新内にあり、親がグラフを保持できる場合に限る。
        // 入力ごとの画像・色・範囲の確認と非対応時の完成画像は各受取口が扱う。
        private bool CanHandOffUpdateGraph(TimelineUpdateScope call, bool parentConsumesComposition = false,
            bool recordedAtDrawBoundary = false)
        {
            var composition = call.ItemCompositionRoot ?? call;
            if (call.Scope.IsSelectedItem || composition.NativeUsage != TimelineSourceUsage.Playing)
            {
                return false;
            }

            if (!composition.Scope.IsNested)
            {
                return call.Scope.IsItem ? call.CanRecordNativePreviewGraph : CanUseRootUpdateGraphs(composition);
            }

            // 描画途中で記録を閉じた入力は、項目の並列バッチを経ず、この合成の描画で消費する。
            // 入力を受け取る側が記録元と使用期限を確かめ、ルートの描画までは親が資源を保持する。
            return (call.CanRecordNativePreviewGraph || (parentConsumesComposition || recordedAtDrawBoundary)
                    && ReferenceEquals(call, composition))
                && composition.Parent is { CanRecordNativePreviewGraph: true, ItemCompositionRoot.Scope.IsNested: false } parent
                && SharesCompositionUpdate(composition.Scope, parent.Scope);
        }

        private static bool SharesCompositionUpdate(NativeTimelineRootScopeConnection.Scope child, NativeTimelineRootScopeConnection.Scope parent) =>
            ReferenceEquals(child.Parent, parent) && child.Token.Frame == parent.Token.Frame
            && child.Token.Context == parent.Token.Context && ReferenceEquals(child.Identity, parent.Identity)
            && child.Context.NativePointer == parent.Context.NativePointer;
        private static bool SupportsParentGroupReaders(NativeEffectSequence sequence, object nativeOwner, int lastGroupStart)
        {
            // 最後の親境界までは、既存の色定義を引き継ぐ実処理器であることを確認する。
            // その境界から先の管理処理器は、既存のグラフ入力か完成画素の経路を選ぶ。
            for (var position = 0; position < sequence.Entries.Count; position++)
            {
                var processor = sequence.TryGetWarmProcessor(nativeOwner, position);
                if (processor is null || (position < lastGroupStart && processor.ManagedBinding is not null))
                {
                    return false;
                }
            }
            return true;
        }

        private ID2D1Image PrepareParentGroupGraphInput(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image input)
        {
            var graph = active.Graph!;
            if (graph.Image.NativePointer != input.NativePointer || !graph.WorkingSupported)
            {
                throw new InvalidOperationException("Parent group drawing input changed before its reader.");
            }

            var scope = call.Scope;
            if (graph.WorkingProgram is { } program)
            {
                var node = CreateParentGroupNode(call, active, program, input);
                call.OwnWorkingNode(node);

                // 描画が終わるまで、入力と変換ノードの両方を現在のフレームで保持する。
                using var converted = node.RetainImage();
                graph.Replace(converted);
                graph.CompletedCurrent = graph.CompletedStaged = false;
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
            GpuEncodingProgram program, ID2D1Image input)
        {
            var scope = call.Scope;
            if (active.Sequence.TryGetWarmProcessor(active.NativeOwner, active.Positions[active.Next]) is not
                    OrdinaryEffectProcessorAdapter { ManagedBinding: null } reader)
            {
                return DirectXWorkingGraphNode.Create(scope.Identity, scope.Context, program, input, PrepareWorkingGraphProgram(program));
            }

            // SDK リーダーが生存する間だけ固定した接続を保持する。
            // ノードの入力は差し替えず、上流の更新と旧フレームの保持は従来のフレーム所有者に任せる。
            return GetDrawingInputHold(reader).CreateNode(scope.Identity, scope.Context, program, input,
                host.Identities.Get(reader), parentBoundary: true);
        }

        private EffectSequenceState BeginInternalGraph(TimelineUpdateScope call, object nativeOwner, NativeEffectSequence sequence, int[] positions,
            DirectXTransformOutputLease? completed, EffectColorState color, EffectColorDescription actual, ProjectColorDefinitionSnapshot definitions,
            ID2D1Image sourceImage, GpuEncodingProgram? program, Action requireFacts, YukkuriMovieMaker.Commons.IGraphicsDevicesAndContext devices,
            bool completedCurrent, bool completedStaged = false, IItem? sourceItem = null)
        {
            var graph = new ItemGraph(sourceImage, program) { CompletedCurrent = completedCurrent, CompletedStaged = completedStaged };
            call.Resources.Add(graph);
            if (completed is not null)
            {
                call.OwnGraphInput((DirectXTransformOutputLease)completed.Retain());
            }

            call.InternalGraphUsed = true;
            var active = new EffectSequenceState(requireFacts, devices, sequence, positions, completed!, color, nativeOwner) { CurrentFrameColor = actual, Definitions = definitions, Graph = graph, SourceItem = sourceItem };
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
            if (!TryInternalProgram(call, sequence, actual, call.Scope.Definitions, out var program, nativeOwner, devices))
            {
                return false;
            }

            requireFacts();
            sequence.RequireCurrent();
            active = BeginInternalGraph(call, nativeOwner, sequence, positions, completed, color, actual, call.Scope.Definitions, graph, program, requireFacts, devices,
                completedCurrent: true, completedStaged: true);
            return true;
        }
        private NativeEffectUpdateResult UpdateInternalGraph(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image image, EffectDescription description,
            Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native)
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
                var position = active.Positions[active.Next];
                if (!candidate.Observe(position, result.Description, output: true))
                {
                    graph.StaticEffects = null;
                    RetireStaticEffectSnapshot(active.NativeOwner!);
                }
                else if (position == candidate.Last)
                {
                    graph.StaticEffects = null;
                    result = ReuseStaticEffectOutput(call, active, candidate, result);
                }
            }
            PublishLiveEffectOutput(active, result, OrdinaryEffectColorTransition.Advance(active.ColorState, active.CurrentStamp));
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

            graph.CompletedCurrent = graph.CompletedStaged = false;
            active.ColorState = color;
            active.Next++;
        }

        private ID2D1Image PrepareInternalManagedInput(TimelineUpdateScope call, EffectSequenceState active, ID2D1Image input)
        {
            var graph = active.Graph!;
            var scope = call.Scope;
            CheckOrdinary(active);
            if (graph.Image.NativePointer != input.NativePointer)
            {
                throw new InvalidOperationException("Managed graph adjacency changed");
            }

            if (!graph.CompletedCurrent)
            {
                var actual = active.CurrentFrameColor ?? throw new InvalidOperationException("Current graph colour absent");
                var definitions = active.Definitions ?? scope.Definitions;
                var frame = scope.Token.Frame;
                var slot = AcquireCopySlot(call, active.NativeOwner!);
                var effect = new EffectExecutionStamp(host.Identities.Get(active.NativeOwner!).LocalId, host.Identities.Get(slot).LocalId,
                    host.Identities.Get(scope.ExecutionGraphics).LocalId, frame.Generation, host.Generation, frame.Generation, frame.Generation, frame.Generation, call.ColorContext);
                var canvas = scope.Canvas.CropRectangle;
                NativeSourceFrameInput? raw = null;
                var errors = new List<Exception>();
                try
                {
                    raw = NativeSourceFrameInput.Acquire(scope.Identity, scope.Context, frame,
                        new(host.Generation, frame.Generation, host.Generation, scope.Identity.Stamp.DeviceGeneration, "native-managed-boundary", 1),
                        actual.Pixels, actual.Encoding, graph.Image, graph.Image, "native-managed-boundary", actual.RgbSemantics,
                        RgbFrameDescriptionResolver.Freeze(definitions.View, actual.Encoding, actual.Pixels, actual.RgbSemantics!),
                        emptyGraphBounds: new(canvas.X, canvas.Y, canvas.Z, canvas.W));
                    InternalCaptureProbeForTests?.Invoke("raw-acquired");
                    var captured = (DirectXTransformOutputLease)host.Frames.RunInternalCapture(scope.Source, scope.Token, effect, raw.Input, (authority, owned) =>
                        slot.ExecuteCapture(authority, owned, effect, null, PreparedRgbExecution.MaterializedCopy(owned.Info, definitions.View, NumericPixelPolicy.StandardCompatible)));
                    call.Resources.Add(captured);
                    InternalCaptureProbeForTests?.Invoke("captured");
                    call.OwnGraphInput((DirectXTransformOutputLease)captured.Retain());
                    active.Producer = captured;
                    graph.CompletedCurrent = true;
                    graph.CompletedStaged = false;
                    Interlocked.Increment(ref InternalGraphCapturesForTests);
                }
                catch (Exception error) { errors.Add(error); }
                finally
                {
                    if (raw is not null)
                    {
                        // 取得した出力が入力を返却してから、元の参照が解放される場合がある。
                        // 非同期の失敗は、既存のルートと接続の終了処理に引き渡す。
                        // それぞれの所有者が、参照を解放できるか判断するときに使う。
                        try
                        {
                            host.Graphics!.TrackRoot(scope.Source.Root, raw.Completion);
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                        try
                        {
                            Track(raw.Completion);
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                        try
                        {
                            raw.Dispose();
                        }
                        catch (Exception cleanup) { errors.Add(cleanup); }
                        if (raw.Completion.IsFaulted)
                        {
                            try
                            {
                                raw.Completion.GetAwaiter().GetResult();
                            }
                            catch (Exception cleanup)
                            {
                                if (!errors.Contains(cleanup))
                                {
                                    errors.Add(cleanup);
                                }
                            }
                        }
                    }
                }
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                if (errors.Count > 1)
                {
                    throw new AggregateException("Managed input capture and return failed", errors);
                }
            }
            if (!graph.CompletedStaged)
            {
                // 上流から完了済みの入力を実際に取り込んだ場合、入口ではまだ発行用に登録していない。
                // カラーマネジメントの公開境界では、同じ入力を登録した使用権とヘッダーが必要になる。
                host.Frames.StageManagedRetained(scope.Source, scope.Token, (ITransformOutputLease)active.Producer.Retain(), active.Producer.Use);
                graph.CompletedStaged = true;
            }
            CheckOrdinary(active);
            var image = active.Producer.RetainNativeImage(scope.Context);
            call.OwnGraphImage(image);
            return image;
        }
        private bool TryUpdateInternalManagedGraph(TimelineUpdateScope call, EffectSequenceState active, ManagedProcessorBinding binding, ID2D1Image input,
            EffectDescription description, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult> native,
            out NativeEffectUpdateResult result)
        {
            result = default;
            if (active.Graph is not { ManagedGraphAllowed: true } graph)
            {
                return false;
            }

            if (description.Usage != TimelineSourceUsage.Playing || binding.NativeGraph is not { } participant
                || active.CurrentFrameColor is not { } inputColor || FrameRasterGeometry.IsEmpty(graph.ReadBounds(call.Scope.Context)))
            {
                return false;
            }

            if (graph.Image.NativePointer != input.NativePointer)
            {
                throw new InvalidOperationException("Managed graph adjacency changed");
            }

            var scope = call.Scope;
            var definitions = active.Definitions ?? scope.Definitions;
            var project = scope.ProjectEffectColor;
            var preparedProject = VideoEffectParticipantBridge.CaptureProject(project);
            var plan = participant.Prepare(inputColor, active.ColorState, preparedProject, definitions.View);
            if (plan is null)
            {
                return false;
            }

            var outputDefinitions = definitions.WithItemSources(plan.Output.Definitions);
            var supported = TryInternalWorkingProgram(call, plan.Output, outputDefinitions, out var program);
            CheckOrdinary(active);
            active.CallingNative = true;
            try
            {
                result = participant.Update(plan, scope.Identity, scope.Context, input, description, native, call.OwnWorkingNode);
            }
            finally { active.CallingNative = false; }
            CheckOrdinary(active);
            if (call.PreviewEffectInputs is { } preview && inputColor.RgbSemantics is { } inputSemantics
                && binding.Participant is VideoEffectParticipantBridge { PreviewObserver: { } observer })
            {
                preview.Record(observer, new(active.ColorState, preparedProject,
                    definitions.View, inputColor.Encoding, inputColor.Pixels, inputSemantics));
            }

            var outputState = plan.Plan.ReinterpretInput is { } reinterpretInput
                ? DirectXColorFrameAccess.FromRgbProcessing(active.ColorState, plan.Output, plan.Plan.OutputReference, project, reinterpretInput, [])
                : DirectXColorFrameAccess.FromColorConversion(active.ColorState, plan.Output, plan.Plan.OutputReference, project);
            PublishLiveEffectOutput(active, result, outputState);
            graph.WorkingProgram = program;
            graph.WorkingSupported = supported;
            active.CurrentFrameColor = plan.Output;
            active.Definitions = outputDefinitions;
            Interlocked.Increment(ref InternalCstGraphUpdatesForTests);
            return true;
        }

        private void AcceptInternalManagedOutput(TimelineUpdateScope call, EffectSequenceState active, DirectXTransformOutputLease output, ID2D1Image image)
        {
            if (output.IsUpdateGraph)
            {
                throw new InvalidOperationException("Managed private boundary requires completed output");
            }

            if (active.CurrentFrameColor is not { } actual || actual.RgbSemantics is null)
            {
                throw new InvalidOperationException("Managed output RGB meaning absent");
            }

            active.Definitions = (active.Definitions ?? call.Scope.Definitions).WithItemSources(actual.Definitions);
            var supported = TryInternalWorkingProgram(call, actual, active.Definitions, out var program);
            var graph = active.Graph!;
            graph.Replace(image);
            graph.WorkingProgram = program;
            graph.WorkingSupported = supported;
            graph.CompletedCurrent = graph.CompletedStaged = true;
            call.OwnGraphInput((DirectXTransformOutputLease)output.Retain());
            Interlocked.Increment(ref InternalGraphManagedForTests);
            AfterInternalManagedForTests?.Invoke(output, call.Scope.Context);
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
                    call.OwnWorkingNode(node);
                    image = node.RetainImage();
                    Interlocked.Increment(ref workingGraphNodes);
                    BeforeWorkingGraphForTests?.Invoke();
                }
                else
                {
                    hold.ClearReusableNode();
                    image = graph.Image.QueryInterface<ID2D1Image>();
                }
                call.OwnGraphImage(graph.Image.QueryInterface<ID2D1Image>());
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
