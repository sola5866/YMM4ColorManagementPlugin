using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using System.Collections;
using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.VideoEffects;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Project.Items;
using FrameTime = YukkuriMovieMaker.Commons.FrameTime;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        internal Action<string, NativeTimelineRootScopeConnection.Scope, ID2D1Image>? DirectCompositeProbeForTests;
        internal Action<object>? DirectCompositeRetiredForTests;

        // パイプラインのアイテム発行だけでなく、SDK のタイムラインそのものも変更から保護する。
        // COM 参照カウントは資源の寿命を保つが、標準処理器による変更は防げない。
        // コマンドリストに記録したグラフを、その変更から別途保護する。
        private readonly Dictionary<object, DirectCompositeUse> directCompositeOwners = new(ReferenceEqualityComparer.Instance);

        private sealed record DirectCompositeUse(object Child, object Outer, FrameExecutionToken ParentToken,
            ID2D1Image Image, NativeWorkingGraphResources Storage, FramePublicationMutationGuard[] Guards);

        private static readonly Type? deferredCompositeItemSource = typeof(GroupItem).Assembly.GetType("YukkuriMovieMaker.Player.Video.EffectedItemSource");
        private static readonly PropertyInfo? deferredCompositeParentEffects = deferredCompositeItemSource?.GetProperty("ParentEffects");
        private static readonly FieldInfo? deferredCompositeOutputs = deferredCompositeItemSource?
            .GetField("effectedSourceOutputs", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool SupportsDeferredCompositeEffect(IVideoEffect effect, OrdinaryEffectProcessorAdapter? processor)
        {
            if (processor is null)
            {
                return false;
            }

            // 処理器を作成済みで、現在のカラーマネジメント接続で描画グラフを受け取れるものを通す。
            // 設定によって完成画像が必要な場合は、既存の管理エフェクト入力で確定する。
            if (processor.ManagedBinding is { } managed)
            {
                return managed is { NativeGraph: not null, Ticket.IsCurrent: true, Participant: IColorFrameEffectParticipant }
                    && SupportsNativeRgb(managed.Participant);
            }

            var type = effect.GetType();
            return type.Assembly == typeof(GroupItem).Assembly
                && type.FullName == "YukkuriMovieMaker.Project.Effects.HlslPixelShaderCodeEffect";
        }

        private static bool HasConnectedDeferredEffects(object resource, IReadOnlyList<IVideoEffect> effects)
        {
            if (effects.Count == 0)
            {
                return true;
            }

            var outputs = deferredCompositeOutputs?.GetValue(resource) as IList;
            // YMM4 が再利用する処理器の一覧には、有効なエフェクトだけが入る。
            var position = 0;
            foreach (var effect in effects)
            {
                if (!effect.IsEnabled)
                {
                    continue;
                }

                if (outputs is not { Count: 1 }
                    || !SupportsDeferredCompositeEffect(effect, NativeEffectSequence.TryGetWarmProcessor(outputs[0], position, effect)))
                {
                    return false;
                }

                position++;
            }
            return true;
        }

        private bool TryConnectDirectCompositeChild(TimelineUpdateScope childCall, ID2D1Image graph)
        {
            if (graph is not ID2D1CommandList
                || childCall.Parent is not { ItemCompositionRoot: { } root, Scene: { } scene } parent
                || !CanHandOffUpdateGraph(childCall, parentConsumesComposition: true) || !scene.CanDeferCompositeChild(childCall, root.Scope)
                || !TryInternalWorkingProgram(parent, childCall.Working, childCall.Scope.Definitions, out var conversion) || conversion is not null)
            {
                return false;
            }

            var scope = childCall.Scope;
            var fps = scope.Member.FPS;
            // SDK の CompositeSource は、同じタイムライン時刻をフレーム番号と FPS の組で表す。
            if (FrameTime.TimeToFrame(childCall.NativePosition, fps) != FrameTime.TimeToFrame(scope.Token.Frame.Position, fps))
            {
                return false;
            }

            var connected = RetainDirectCompositeChild(childCall, parent, root, graph);
            scene.AcceptDirectChild(childCall, connected);
            DirectCompositeProbeForTests?.Invoke("connected", scope, graph);
            return true;
        }

        private DirectCompositeUse RetainDirectCompositeChild(TimelineUpdateScope childCall, TimelineUpdateScope parent,
            TimelineUpdateScope root, ID2D1Image graph)
        {
            var scope = childCall.Scope;
            var storage = new NativeWorkingGraphResources();
            DirectCompositeUse connected;
            try
            {
                scope.RequireCurrent();
                var image = graph.QueryInterface<ID2D1Image>();
                storage.AddImage(image);
                if (childCall.RetainGraphResources() is { } bundle)
                {
                    storage.Add(bundle);
                }

                var retainedUses = new HashSet<IFrameUse>(ReferenceEqualityComparer.Instance);
                foreach (var input in childCall.WorkingInputs.Concat(childCall.WorkingGraphInputs))
                {
                    if (!retainedUses.Add(input.Use))
                    {
                        continue;
                    }

                    using var retained = host.Frames.RetainSharedInput(scope.Source, scope.Token, input.Use, input.Info);
                    storage.AddInput((DirectXTransformOutputLease)retained.TakeLease());
                }
                scope.RequireCurrent();
                connected = new(scope.Native, root.Scope.Native, parent.Scope.Token, image, storage, [.. childCall.ItemGraphGuards]);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closedSources.TryGetValue(scope.Native, out _), scope.Native);
                    if (!directCompositeOwners.TryAdd(scope.Native, connected))
                    {
                        throw new InvalidOperationException("A deferred composite child already belongs to a parent drawing.");
                    }

                    root.DirectCompositeUses.Add(connected);
                }
            }
            catch (Exception failure)
            {
                try
                {
                    storage.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }

            childCall.ItemGraphGuards.Clear();
            return connected;
        }

        private void ReturnDirectComposite(DirectCompositeUse use)
        {
            try
            {
                use.Storage.Dispose();
                foreach (var guard in use.Guards)
                {
                    guard.Dispose();
                }
            }
            catch (Exception failure) { IsolateDirectComposite(use, failure); throw; }
            lock (gate)
            {
                directCompositeOwners.Remove(use.Child);
            }

            DirectCompositeRetiredForTests?.Invoke(use.Child);
        }

        private void IsolateDirectComposite(DirectCompositeUse use, Exception failure)
        {
            roots.ProtectNativeDisposal(use.Child, failure);
            roots.ProtectNativeDisposal(use.Outer, failure);
            // 処理の完了を確認できない場合は、今回の入力参照と変更防止ガードを保持する。
            lock (retentionGate)
            {
                retained.Add(this);
            }
        }

        private void ProtectItemGraphDisposal(object native, Exception failure)
        {
            DirectCompositeUse[] uses;
            lock (gate)
            {
                uses = directCompositeOwners.Values.Where(use => ReferenceEquals(use.Outer, native)).ToArray();
            }

            foreach (var use in uses)
            {
                IsolateDirectComposite(use, failure);
            }

            roots.ProtectNativeDisposal(native, failure);
        }

        internal bool AllowsPreviewNativeOutput(object native) =>
            AllowsNativeOutput(native) || current.Value?.Scene?.AllowsDirectChildOutput(native) == true;

        private sealed partial class SceneCall
        {
            internal DirectCompositeUse? DirectChild
            {
                get; private set;
            }

            internal bool CanDeferCompositeChild(TimelineUpdateScope childCall, NativeTimelineRootScopeConnection.Scope rootScope)
            {
                var scope = childCall.Scope;
                var parentScope = parent.Scope;
                var working = childCall.Working;
                var parentWorking = parent.Working;
                var outerContext = rootScope.Token.Context;
                return composite && transition is null && parentScope.IsItem && parentScope.NativeAncestry.Length == 1
                    && parentScope.Token.Usage == "Playing" && Copy is null && DirectChild is null
                    && ReferenceEquals(child, scope.Native) && ReferenceEquals(ActualChild, scope.Native)
                    && SharesCompositionUpdate(scope, parentScope)
                    && nativeIdentity.Stamp.DeviceId == scope.Token.Context.DeviceId && nativeIdentity.Stamp.QueueId == scope.Token.Context.QueueId
                    && outerContext.DeviceId == scope.Token.Context.DeviceId && outerContext.QueueId == scope.Token.Context.QueueId
                    && rootScope.Identity.NativeD2dDeviceIdentity == scope.Identity.NativeD2dDeviceIdentity
                    && rootScope.Token.Frame.UpdateSequence == scope.Token.Frame.UpdateSequence && rootScope.Token.Frame.Position == scope.Token.Frame.Position
                    && working.Encoding.Equals(parentWorking.Encoding) && working.Pixels == parentWorking.Pixels && working.RgbSemantics == parentWorking.RgbSemantics
                    && parent.ItemResource is { } resource && deferredCompositeParentEffects is { } effects
                    && effects.DeclaringType?.IsInstanceOfType(resource) == true
                    && effects.GetValue(resource) is ICollection { Count: 0 }
                    && HasConnectedDeferredEffects(resource, item.VideoEffects);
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
                    return owner.directCompositeOwners.TryGetValue(use.Child, out var held) && ReferenceEquals(use, held);
                }
            }

            private bool readingDirectChildOutput;

            internal bool AllowsDirectChildOutput(object nativeChild)
            {
                if (!readingDirectChildOutput || DirectChild is not { } use || !ReferenceEquals(nativeChild, use.Child))
                {
                    return false;
                }

                Check();
                parent.Scope.RequireCurrent();
                return IsDirectChildCurrent(use);
            }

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
