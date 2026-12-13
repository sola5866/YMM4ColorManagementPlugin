using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Project.Items;
using FrameTime = YukkuriMovieMaker.Commons.FrameTime;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<string, NativeTimelineRootScopeConnection.Scope, ID2D1Image>? DirectCompositeProbeForTests;
        internal Action<object>? DirectCompositeRetiredForTests;
        internal Action? BeforeDirectCompositeReturnForTests;
        internal bool IsDirectCompositeProtectedForTests(object source) => roots.IsNativeDisposalProtected(source);
        internal int DirectCompositeOwnerCountForTests
        {
            get
            {
                lock (gate)
                {
                    return directCompositeParents.Count;
                }
            }
        }

        // この索引では、親の評価が終わるまで標準 SDK の Update と Dispose を止める。
        // 子画像とその依存の返却権は親の台帳だけが持つ。
        private readonly Dictionary<object, object> directCompositeParents = new(ReferenceEqualityComparer.Instance);

        private sealed class DirectCompositeUse(NativeTimelineCompositionConnection owner, object child, FrameExecutionToken parentToken,
            ID2D1Image image, NativeWorkingGraphResources dependencies) : IDisposable
        {
            internal object Child => child;
            internal FrameExecutionToken ParentToken => parentToken;
            internal ID2D1Image Image => image;

            public void Dispose()
            {
                owner.BeforeDirectCompositeReturnForTests?.Invoke();
                dependencies.Dispose();
                lock (owner.gate)
                {
                    owner.directCompositeParents.Remove(child);
                }

                owner.DirectCompositeRetiredForTests?.Invoke(child);
            }
        }

        private bool TryConnectDirectCompositeChild(TimelineUpdateScope childCall, ID2D1Image graph)
        {
            if (graph is not ID2D1CommandList
                || childCall.Parent is not { ItemCompositionRoot: { } root, Scene: { } scene } parent
                || !scene.CanPublishDirectChild)
            {
                return false;
            }

            var scope = childCall.Scope;
            var connected = RetainDirectCompositeChild(childCall, parent, root, graph);
            scene.AcceptDirectChild(childCall, connected);
            DirectCompositeProbeForTests?.Invoke("connected", scope, graph);
            return true;
        }

        private DirectCompositeUse RetainDirectCompositeChild(TimelineUpdateScope childCall, TimelineUpdateScope parent,
            TimelineUpdateScope root, ID2D1Image graph)
        {
            var scope = childCall.Scope;
            scope.RequireCurrent();
            var image = graph.QueryInterface<ID2D1Image>();
            childCall.OwnGraphDependency(image);
            scope.RequireCurrent();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closedSources.TryGetValue(scope.Native, out _), scope.Native);
                if (!directCompositeParents.TryAdd(scope.Native, root.Scope.Native))
                {
                    throw new InvalidOperationException("A deferred composite child already belongs to a parent drawing.");
                }

                var dependencies = childCall.TakeGraphResources()!;
                var connected = new DirectCompositeUse(this, scope.Native, parent.Scope.Token, image, dependencies);
                try
                {
                    root.OwnDirectComposite(connected);
                }
                catch (Exception failure)
                {
                    dependencies.Isolate();
                    ProtectItemGraphDisposal(root.Scope.Native, failure);
                    throw;
                }

                return connected;
            }
        }

        private void ProtectItemGraphDisposal(object native, Exception failure)
        {
            var affected = new HashSet<object>(ReferenceEqualityComparer.Instance) { native };
            lock (gate)
            {
                foreach (var child in directCompositeParents.Keys)
                {
                    var ancestor = child;
                    while (directCompositeParents.TryGetValue(ancestor, out var consumer))
                    {
                        if (ReferenceEquals(consumer, native))
                        {
                            affected.Add(child);
                            break;
                        }
                        ancestor = consumer;
                    }
                }
            }

            foreach (var source in affected)
            {
                roots.ProtectNativeDisposal(source, failure);
            }

            RetainAfterFailure();
        }

        private sealed partial class SceneCall
        {
            internal DirectCompositeUse? DirectChild
            {
                get; private set;
            }

            internal bool CanPublishDirectChild { get; private set; }

            internal bool AdmitDirectCompositeChild(TimelineUpdateScope childCall, TimelineUpdateScope root)
            {
                var scope = childCall.Scope;
                var parentScope = parent.Scope;
                var working = childCall.Working;
                var parentWorking = parent.Working;
                var rootScope = root.Scope;
                var outerContext = rootScope.Token.Context;
                var fps = scope.Member.FPS;
                // YMM4 は ImageCenter とアフィン接続で同じ子画像を読む。
                // エフェクトの入力条件は、その後の標準エフェクト更新で受け付ける。
                CanPublishDirectChild = composite && item is GroupItem && transition is null && parentScope.IsItem
                    && !childCall.ObserveStaticComposite
                    && ReferenceEquals(child, scope.Native) && ReferenceEquals(ActualChild, scope.Native)
                    && nativeIdentity.Stamp.DeviceId == scope.Token.Context.DeviceId && nativeIdentity.Stamp.QueueId == scope.Token.Context.QueueId
                    && outerContext.DeviceId == scope.Token.Context.DeviceId && outerContext.QueueId == scope.Token.Context.QueueId
                    && rootScope.Identity.NativeD2dDeviceIdentity == scope.Identity.NativeD2dDeviceIdentity
                    && rootScope.Token.Frame.UpdateSequence == scope.Token.Frame.UpdateSequence && rootScope.Token.Frame.Position == scope.Token.Frame.Position
                    && working.Encoding.Equals(parentWorking.Encoding) && working.Pixels == parentWorking.Pixels && working.RgbSemantics == parentWorking.RgbSemantics
                    && working.Pixels.Alpha == AlphaMode.Premultiplied
                    && working.RgbSemantics is { Luminance: RgbLuminanceState.Absolute }
                    && scope.Context.RenderingControls.BufferPrecision == BufferPrecision.PerChannel32Float
                    && FrameTime.TimeToFrame(childCall.NativePosition, fps) == FrameTime.TimeToFrame(scope.Token.Frame.Position, fps);
                return CanPublishDirectChild;
            }

            internal DirectXTransformOutputLease CaptureDirectInput(ISourceOutput actual)
            {
                // ImageCenter とアフィンを確定した後、完成面を使う入口へその実画像を渡す。
                RequireForInput(actual);
                var copy = owner.CaptureWorkingRgb(parent, actual.Output, native, intermediate: true);
                parent.OwnGraphDependency(copy);
                parent.FinalOutputs.Add(copy);
                return copy;
            }

            internal void AcceptDirectChild(TimelineUpdateScope childCall, DirectCompositeUse use)
            {
                CheckSource();
                if (closed || !ReferenceEquals(owner.RequireCall(), childCall) || !ReferenceEquals(parent.Scene, this)
                    || !IsDirectChildCurrent(use) || !ReferenceEquals(use.Child, childCall.Scope.Native))
                {
                    throw new InvalidOperationException("Direct composite changed its parent before connection.");
                }

                DirectChild = use;
                var working = parent.Working;
                InputInterpretation = ManagedInputInterpretation.Merge(childCall.InputInterpretations.Values)
                    .WithProjectBasis(parent.Scope.ProjectEffectColor).WithProcessingBasis(working.Encoding, working.Semantics).WithoutSourcePeak();
            }

            private bool IsDirectChildCurrent(DirectCompositeUse use)
            {
                if (!ReferenceEquals(child, use.Child) || !ReferenceEquals(ActualChild, use.Child)
                    || !ReferenceEquals(parent.Scope.Token, use.ParentToken) || use.Image.NativePointer == 0)
                {
                    return false;
                }

                lock (owner.gate)
                {
                    return owner.directCompositeParents.TryGetValue(use.Child, out var outer)
                        && ReferenceEquals(outer, parent.ItemCompositionRoot?.Scope.Native);
                }
            }

            private bool readingDirectChildOutput;

            private ID2D1Image ReadDirectChild(IDrawable nativeChild)
            {
                var use = DirectChild!;
                if (readingDirectChildOutput || !IsDirectChildCurrent(use))
                {
                    throw new InvalidOperationException("Direct composite escaped its exact parent Update.");
                }

                ID2D1Image? output;
                readingDirectChildOutput = true;
                try
                {
                    output = nativeChild.Output;
                }
                finally
                {
                    readingDirectChildOutput = false;
                }

                // このフレームの参照と変更防止ガードが保護している画像だけを接続する。
                if (output is null || output.NativePointer == 0 || output.NativePointer != use.Image.NativePointer)
                {
                    throw new InvalidOperationException("Standard child Output differs from the protected composite image.");
                }

                if (imagePointer == 0)
                {
                    parent.InternalGraphUsed = true;
                    imagePointer = output.NativePointer;
                    owner.DirectCompositeProbeForTests?.Invoke("parent-read", parent.Scope, output);
                }
                return output;
            }
        }
    }
}
