using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Brushes;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineInputs;
using YMM4ColorManagementPlugin.Integration.Sources.TimelineReads;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Updates;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using FrameImageHold = YMM4ColorManagementPlugin.Rendering.DirectX.FrameImageHold;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.SourceUpdates;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Integration.Projects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<object, Guid, TimeSpan, bool>? RootEnteredForTests
        {
            get; set;
        }

        private readonly ThreadLocal<TimelineUpdateScope?> current = new();
        private readonly ConditionalWeakTable<object, EffectPreviewInputBatch.PublishedInputs> publishedEffectInputs = new();

        private long nextColorContext;

        internal bool IsUpdating => current.Value is not null;

        internal Action<NativeTimelineRootScopeConnection.Scope, DirectXTransformOutputLease>? AfterNestedCopyForTests
        {
            get; set;
        }

        internal Action<string, DirectXCompletionMarker?>? CompletionProbeForTests
        {
            get; set;
        }

        private NativeRootUpdate Begin(object native, TimeSpan position, TimelineSourceUsage usage)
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
                if (directCompositeParents.ContainsKey(native))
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
                return default;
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
                RetireRootConsumers(native, root);
                SweepInactiveStaticEffectSnapshots();
            }
            var nativeUse = host.Graphics!.EnterRoot(root);
            NativeTimelineRootScopeConnection.Scope? acquiredScope = null;
            TimelineUpdateScope? acquiredCall = null;
            try
            {
                var skipPreview = false;
                var scope = parent is null
                    ? correspondence.Begin(native, position, usage, out skipPreview)
                    : correspondence.BeginNested(native, usage, parent.Scope);
                acquiredScope = scope;
                if (scope is null)
                {
                    nativeUse.Dispose();
                    return new(null, skipPreview);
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
                return new(call);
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
            // Attach はグラフの発行だけを要求する。標準出力を遅延できるのは、今回の更新を
            // 引き受けた読取り側が、必要なら外側の BeginDraw 前に取得を済ませる場合に限る。
            if (IsInteractiveRoot(call) && !SelectedItemReadConnection.IsFrameBufferInputSource(scope.Native))
            {
                call.DeferStandardOutput = host.PreDrawReaders.Prepare(scope.Native, scope.Graphics, out var prepareLinearDecode);
                scope.RequireCurrent();
                if (prepareLinearDecode)
                {
                    QueueLinearDecode(call.WorkingPlan);
                }
                call.PublishReaderGraph = UpdatedTimelineReads.HasGraphReader(scope.Native, scope.Context);
            }
            // 元の画像を渡すルートでは、外部の返却先へ GPU の実完了を示す。
            // 背景だけなら、このコンテキストで確保したローカル入力だけがあり、同じキューで再使用する。
            call.QueueOrderedGraph = call.PublishReaderGraph && call.BackgroundOnlyGraph
                && !call.HasEvaluationDependencies
                && call.WorkingGraphInputs.Count == 0 && call.WorkingInputs.All(input => ReferenceEquals(input, call.WorkingBackground));
            var publishNativeGraph = call.PublishReaderGraph || CanPublishWriterGraph(call);
            var brush = call.Parent?.SceneBrush;
            using var producer = publishNativeGraph ? DirectXCompletionMarker.Acquire(scope.Identity, scope.Context) : null;
            var seed = producer ?? call.Loops.FirstOrDefault()?.CompletionMarkerForTests;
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
                        captured = brush is null ? CaptureOrReuseStaticComposite(call, graph, call.DeferStandardOutput && call.NativeUsage == TimelineSourceUsage.Playing)
                            : CaptureWorkingRgb(call, graph, scope.Native, readTarget: brush.Target);
                        call.Resources.Add(captured);
                        if (!captured.IsQueuedRoot)
                        {
                            call.GraphUpdateCompleted = true;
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
            internal ColorEncodingPlan WorkingPlan => working.Plan;
            private System.Numerics.Vector3? workingBlack;
            internal System.Numerics.Vector3 WorkingBlack => workingBlack ??= ColorEncodingBlackLevel.Resolve(working.Plan);
            internal readonly List<DirectXTransformOutputLease> WorkingInputs = [];
            internal readonly List<DirectXTransformOutputLease> WorkingGraphInputs = [];
            internal EffectColorDescription? SelectedReadColor;
            internal bool HasEvaluationDependencies => evaluationDependencies is not null;
            internal bool HasDirectComposite { get; private set; }

            internal void PinItemGraph(FramePublicationMutationGuard guard)
            {
                EnsureEvaluationDependencies();
                itemGraphPins!.Add(guard);
            }

            internal void OwnDirectComposite(DirectCompositeUse use)
            {
                EnsureEvaluationDependencies();
                directComposites!.Add(use);
                HasDirectComposite = true;
            }

            internal void OwnGraphDependency(IDisposable owned)
            {
                try
                {
                    (graphResources ??= new()).Add(owned);
                }
                catch (Exception failure)
                {
                    try
                    {
                        owned.Dispose();
                    }
                    catch (Exception cleanup)
                    {
                        throw new AggregateException(failure, cleanup);
                    }

                    throw;
                }
            }

            internal void HoldBrushInput(FrameImageHold hold)
            {
                try
                {
                    Scope.RequireCurrent();
                }
                catch
                {
                    hold.Dispose();
                    throw;
                }

                OwnGraphDependency(hold);
                InternalGraphUsed = true;
            }

            internal void OwnBrushVideo(NativeBitmapBrushVideoFrame owned)
            {
                OwnGraphDependency(owned);
                InternalGraphUsed = true;
            }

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
            internal bool DeferStandardOutput;
            internal bool PublishReaderGraph;
            internal bool BackgroundOnlyGraph;
            internal bool QueueOrderedGraph;
            internal TimelineUpdateScope? ItemCompositionRoot
            {
                get; init;
            }
            internal bool CanRecordUpdateGraph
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
            private NativeWorkingGraphResources? evaluationDependencies;
            private NativeWorkingGraphResources? itemGraphPins;
            private NativeWorkingGraphResources? directComposites;

            private void EnsureEvaluationDependencies()
            {
                if (evaluationDependencies is not null)
                {
                    return;
                }

                // 発行済みの描画入力は次回の差し替えまで画像を保持する。
                // 更新は親の描画資源、直接合成した子、親の変更防止の順に返却する。
                evaluationDependencies = new();
                itemGraphPins = new();
                directComposites = new();
                evaluationDependencies.Add(itemGraphPins);
                evaluationDependencies.Add(directComposites);
                evaluationDependencies.Add(graphResources ??= new());
            }

            internal NativeWorkingGraphResources? RetainGraphResources() => graphResources?.Retain();

            internal NativeWorkingGraphResources? TakeGraphResources()
            {
                var owned = evaluationDependencies ?? graphResources;
                graphResources = null;
                evaluationDependencies = null;
                itemGraphPins = null;
                directComposites = null;
                HasDirectComposite = false;
                return owned;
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
            internal readonly System.Collections.Concurrent.ConcurrentDictionary<ISourceOutput, NativeStockLeafObservation> Leaves = new(ReferenceEqualityComparer.Instance);
            internal Dictionary<YukkuriMovieMaker.Project.Items.TextItem, NativeGeneratedTextObservation>? GeneratedTexts;
            internal Dictionary<ISourceOutput, (YukkuriMovieMaker.Project.Items.VideoItem Item, ColorOutputInfo? Publication)>? StandardVideoInputs;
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
                            (evaluationDependencies ?? graphResources)?.Isolate();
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
                try
                {
                    while (Resources.Count != 0)
                    {
                        Resources[^1].Dispose();
                        Resources.RemoveAt(Resources.Count - 1);
                    }
                }
                catch (Exception failure)
                {
                    // 発行した画像の返却に失敗した場合は、手元と発行先の両方で入力を保持する。
                    var remaining = new NativeWorkingGraphResources();
                    foreach (var resource in Resources)
                    {
                        remaining.Add(resource);
                    }

                    remaining.Isolate();
                    (evaluationDependencies ?? graphResources)?.Isolate();
                    owner.IsolateRootEvaluation(scope.Native, failure);
                    owner.ProtectNativeMutation(scope, failure);
                    errors.Add(failure);
                }

                try
                {
                    if (HasEvaluationDependencies && !GraphUpdateCompleted)
                    {
                        var failure = NativeFailure ?? new InvalidOperationException("Root graph evaluation did not close normally.");
                        (evaluationDependencies ?? graphResources)?.Isolate();
                        owner.ProtectItemGraphDisposal(scope.Native, failure);
                        owner.ProtectNativeMutation(scope, failure);
                        errors.Add(failure);
                    }
                    else
                    {
                        (evaluationDependencies ?? graphResources)?.Dispose();
                    }
                }
                catch (Exception error)
                {
                    owner.ProtectItemGraphDisposal(scope.Native, error);
                    owner.ProtectNativeMutation(scope, error);
                    errors.Add(error);
                }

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
                if (errors.Count == 0 && completed && !scope.IsNested && !scope.IsItem && !scope.IsSelectedItem)
                {
                    try
                    {
                        owner.RegisterReaderRoot(scope.Native, scope.Token, scope.Canvas, QueueOrderedGraph);
                        owner.PublishStandardOutput(this);
                    }
                    catch (Exception error) { errors.Add(error); }
                }

                if (errors.Count != 0)
                {
                    if (!GraphUpdateCompleted || owner.HasRetainedRootEvaluation(scope.Native))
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

        internal Task StopRootUpdates() => roots.StopUpdates();
    }
}
