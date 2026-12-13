using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YMM4ColorManagementPlugin.ColorPipeline.Composition;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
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
                        CanRecordUpdateGraph = parent.CanRecordUpdateGraph,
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
                var working = parent.Working;
                var input = branch.Copy.Header;
                if (!input.PixelEncoding.Equals(working.Encoding) || input.Encoding != working.Pixels
                    || input.RgbSemantics != working.RgbSemantics)
                {
                    throw new InvalidOperationException("Transition branch does not match the parent's working color.");
                }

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
            public void BeforeSourceUpdate(YMM4ColorManagementPlugin.Rendering.DirectX.IColorTransitionSource source)
            {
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

                foreach (var branch in new[] { after, before })
                {
                    try { branch.Receipt?.Dispose(); }
                    catch (Exception error) { errors.Add(error); }
                }

                try { permit.Dispose(); }
                catch (Exception error) { errors.Add(error); }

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
            // 子シーン内では同じ更新のグラフを使い、親には色を確定した完成面を渡す。
            internal bool IsSceneItem => !composite && transition is null && item is YukkuriMovieMaker.Project.Items.SceneItem;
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
    }
}
