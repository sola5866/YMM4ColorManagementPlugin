using YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline.RootUpdates;
using System.Collections.Concurrent;
using System.Reflection;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Project.Items;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Placement;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.HostLifecycle;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.InternalHooks.TimelineUpdate;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline
{
    internal sealed partial class NativeTimelineCompositionConnection
    {
        private sealed record RootItemEvaluation(FrameSourceHandle Source, List<FramePublicationMutationGuard> Guards,
            List<DirectCompositeUse> Composites, DirectXTransformOutputLease? QueuedRoot);
        private readonly Dictionary<object, RootItemEvaluation> itemGraphEvaluations = new(ReferenceEqualityComparer.Instance);
        private static readonly HashSet<FramePublicationMutationGuard> isolatedItemGraphs = [];
        private INativeItemUpdateBatch BeginItemBatch()
        {
            var call = RequireCall();
            var resources = call.Scope.FreezeItemResources();
            call.ObserveStaticComposite = CanObserveStaticComposite(call, resources);
            if (call.Parent?.Scene?.IsCompositeSnapshotCandidate == true)
            {
                StaticCompositeSnapshotProbeForTests?.Invoke($"observe:{call.ObserveStaticComposite}:{resources.Count}");
            }

            correspondence.RetireMissingItems(call.Scope, resources);
            var canRecordNativePreviewGraph = CanRecordNativePreviewGraph(call);
            return new ItemBatch(this, call, host.Frames.BeginItemBatch(call.Scope.Source, call.Scope.Token), resources, canRecordNativePreviewGraph);
        }

        private bool CanRecordNativePreviewGraph(TimelineUpdateScope call)
        {
            if (!CanHandOffUpdateGraph(call, parentConsumesComposition: true))
            {
                return false;
            }

            if (!call.Scope.IsNested)
            {
                return true;
            }

            return call.Parent is { ItemCompositionRoot: { } outer, Scene: { } scene } parent
                && scene.CanDeferCompositeChild(call, outer.Scope)
                && TryInternalWorkingProgram(parent, call.Working, call.Scope.Definitions, out var conversion) && conversion is null;
        }
        private void CompletePreviousQueuedRoot(object native)
        {
            DirectXTransformOutputLease? pending;
            lock (gate)
            {
                pending = (DirectXTransformOutputLease?)itemGraphEvaluations.GetValueOrDefault(native)?.QueuedRoot?.Retain();
            }
            using (pending)
            {
                pending?.CompleteQueuedRoot();
            }
        }
        private void ReleasePreviousItemGraphs(object native)
        {
            RootItemEvaluation? evaluation;
            lock (gate)
            {
                if (!itemGraphEvaluations.Remove(native, out evaluation))
                {
                    return;
                }
            }
            evaluation.QueuedRoot?.Dispose();
            foreach (var use in evaluation.Composites)
            {
                ReturnDirectComposite(use);
            }

            foreach (var guard in evaluation.Guards)
            {
                guard.Dispose();
            }
        }
        private void ReleaseClosedItemGraphs(object native)
        {
            lock (gate)
            {
                if (itemGraphEvaluations.TryGetValue(native, out var evaluation) && !evaluation.Source.ClosedWithNormalGpuProof)
                {
                    throw new InvalidOperationException("Closed root evaluation has no normal GPU retirement proof.");
                }
            }

            ReleasePreviousItemGraphs(native);
        }
        private async Task RetireItemGraphsForTerminal()
        {
            KeyValuePair<object, RootItemEvaluation>[] evaluations;
            lock (gate)
            {
                evaluations = itemGraphEvaluations.ToArray();
            }

            var failures = new List<Exception>();
            foreach (var evaluation in evaluations)
            {
                try
                {
                    await evaluation.Value.Source.Closure.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    ReleaseClosedItemGraphs(evaluation.Key);
                }
                catch (Exception failure) { ProtectItemGraphDisposal(evaluation.Key, failure); failures.Add(failure); }
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Root graph evaluation retirement failed.", failures);
            }
        }
        private void ReleaseItemGraphs(TimelineUpdateScope call)
        {
            foreach (var use in call.DirectCompositeUses)
            {
                ReturnDirectComposite(use);
            }

            call.DirectCompositeUses.Clear();
            foreach (var guard in call.ItemGraphGuards)
            {
                guard.Dispose();
            }

            call.ItemGraphGuards.Clear();
        }
        private void PreserveItemGraphs(TimelineUpdateScope call, DirectXTransformOutputLease? queuedRoot = null)
        {
            if (call.ItemGraphGuards.Count == 0 && call.DirectCompositeUses.Count == 0 && queuedRoot is null)
            {
                return;
            }

            lock (gate)
            {
                if (itemGraphEvaluations.ContainsKey(call.Scope.Native))
                {
                    throw new InvalidOperationException("Previous root evaluation authority was not retired.");
                }
                itemGraphEvaluations.Add(call.Scope.Native, new(call.Scope.Source, [.. call.ItemGraphGuards], [.. call.DirectCompositeUses],
                    (DirectXTransformOutputLease?)queuedRoot?.Retain()));
                call.ItemGraphGuards.Clear();
                call.DirectCompositeUses.Clear();
            }
        }
        private void IsolateItemGraphs(TimelineUpdateScope call)
        {
            var failure = call.NativeFailure ?? new InvalidOperationException("Native root graph evaluation has no normal retirement proof.");
            ProtectNativeMutation(call.Scope, failure);
            foreach (var use in call.DirectCompositeUses)
            {
                IsolateDirectComposite(use, failure);
            }

            call.DirectCompositeUses.Clear();
            lock (retentionGate)
            {
                foreach (var guard in call.ItemGraphGuards)
                {
                    isolatedItemGraphs.Add(guard);
                }
            }

            call.ItemGraphGuards.Clear();
        }
        private void ProtectNativeMutation(NativeTimelineRootScopeConnection.Scope scope, Exception cause)
        {
            foreach (var native in scope.NativeAncestry)
            {
                roots.ProtectNativeDisposal(native, cause);
            }

            lock (retentionGate)
            {
                retained.Add(this);
            }
        }
        private sealed record ItemOutput(IFrameUse Use, ColorFrameInfo Header);
        private sealed class ItemReceipt(FrameSourceHandle source, FrameExecutionToken token, ID2D1DeviceContext context,
            ItemOutput[] working, ItemOutput[] graphInputs, ItemOutput[] finals,
            KeyValuePair<object, ManagedInputInterpretation>[] interpretations, NativeWorkingGraphResources? resources,
            StaticImageKey? staticImage) : IDisposable
        {
            internal FrameSourceHandle Source => source; internal FrameExecutionToken Token => token;
            internal ID2D1DeviceContext Context => context;
            internal ItemOutput[] Working => working; internal ItemOutput[] GraphInputs => graphInputs; internal ItemOutput[] Finals => finals;
            internal KeyValuePair<object, ManagedInputInterpretation>[] Interpretations => interpretations;
            internal StaticImageKey? StaticImage => staticImage;
            internal NativeWorkingGraphResources? TakeResources()
            {
                var owned = resources;
                resources = null;
                return owned;
            }
            public void Dispose()
            {
                resources?.Dispose();
                resources = null;
            }
        }
        private void PublishItem(TimelineUpdateScope call)
        {
            var scope = call.Scope;
            var seed = call.Loops.FirstOrDefault()?.CompletionMarkerForTests ?? call.Managed.FirstOrDefault()?.CompletionMarkerForTests;
            using var submission = seed?.BeginSubmissionBatch(scope.Token.Context);
            foreach (var loop in call.Loops)
            {
                loop.EnqueueNativeCompletion(submission);
            }

            foreach (var managed in call.Managed)
            {
                managed.EnqueueNativeCompletion(submission);
            }

            submission?.Submit();
            foreach (var loop in call.Loops)
            {
                loop.CompleteNativeUpdate();
            }

            foreach (var managed in call.Managed)
            {
                managed.CompleteNativeUpdate();
            }

            scope.RequireCurrent();
            host.Frames.PublishTransforms(scope.Source, scope.Token);
            scope.Token.PublishRetirement(true);
            host.Frames.CompleteItemPublication(scope.Source, scope.Token);
            call.GraphUpdateCompleted = true;
            call.CompletedItem = new(scope.Source, scope.Token, scope.Context, Freeze(call.WorkingInputs), Freeze(call.WorkingGraphInputs),
                Freeze(call.FinalOutputs), call.InputInterpretations.ToArray(), call.RetainGraphResources(),
                call.StaticImageInputCount == 1 ? call.StaticImage : null);
            static ItemOutput[] Freeze(IEnumerable<DirectXTransformOutputLease> values) => values.Select(value => new ItemOutput(value.Use, value.Info)).ToArray();
        }
        private DirectXTransformOutputLease? ImportItemReceipt(TimelineUpdateScope root, ItemReceipt receipt,
            Action requirePermit, ItemOutput? requested = null)
        {
            if (!host.Frames.IsItemPublicationCompleted(receipt.Source, receipt.Token)
                || !host.Frames.TryBeginRead(receipt.Source, receipt.Token.Frame, receipt.Token.Context, out var read) || read is null)
            {
                throw new InvalidOperationException("Item publication was not normally complete at root join.");
            }

            using (read)
            {
                root.ItemGraphGuards.Add(read.PinCompletedItemGraph());
                var imports = new Dictionary<IFrameUse, DirectXTransformOutputLease>(ReferenceEqualityComparer.Instance);
                var authority = host.Frames.AcquireUpdateReadAuthority(root.Scope.Source, root.Scope.Token);
                DirectXTransformOutputLease Import(ItemOutput value)
                {
                    if (imports.TryGetValue(value.Use, out var known))
                    {
                        return known;
                    }

                    using var retained = read.RetainPublishedInput(value.Use, value.Header, out var ticket);
                    var source = (DirectXTransformOutputLease)retained.Lease;
                    var imported = source.ImportCompletedItemGraph(receipt.Context, retained.Snapshot, ticket, root.Scope.Token.Frame,
                        root.Scope.Identity, root.Scope.Context, authority, managedEffectUses, Require);
                    root.Resources.Add(imported);
                    host.Frames.StageManagedRetained(root.Scope.Source, root.Scope.Token, (ITransformOutputLease)imported.Retain(), imported.Use);
                    imports.Add(value.Use, imported);
                    return imported;
                }
                void Require()
                {
                    root.Scope.RequireCurrent();
                    requirePermit();
                    if (!read.CanCommitNative || !host.Frames.IsItemPublicationCompleted(receipt.Source, receipt.Token))
                    {
                        throw new InvalidOperationException("Item or exact parent authority changed during root import.");
                    }
                }
                foreach (var value in receipt.Working)
                {
                    root.WorkingInputs.Add(Import(value));
                }

                foreach (var value in receipt.GraphInputs)
                {
                    root.WorkingGraphInputs.Add(Import(value));
                }

                foreach (var value in receipt.Finals)
                {
                    root.FinalOutputs.Add(Import(value));
                }

                foreach (var value in receipt.Interpretations)
                {
                    root.InputInterpretations[value.Key] = value.Value;
                }

                if (receipt.TakeResources() is { } owned)
                {
                    root.OwnGraphBundle(owned);
                }
                return requested is null ? null : Import(requested);
            }
        }

        private sealed class ItemBatch(NativeTimelineCompositionConnection owner, TimelineUpdateScope root, FrameItemUpdateBatch permit,
            Dictionary<object, IVideoItem> resources, bool canRecordNativePreviewGraph) : INativeItemUpdateBatch
        {
            private readonly ConcurrentDictionary<object, ItemReceipt> receipts = new(ReferenceEqualityComparer.Instance);
            private int started; private bool completed, closed;
            public void BindLoopReturn(IDisposable loop)
            {
                if (root.ItemLoop is not null)
                {
                    throw new InvalidOperationException("Root already owns an item loop.");
                }

                root.ItemLoop = loop;
            }
            public INativeRootUpdateScope Begin(object resource)
            {
                var pair = TimelineItemUpdateConnection.ReadEntry(resource);
                var layer = pair.Item.Layer;
                RequirePermit(layer);
                if (!resources.TryGetValue(pair.Native, out var exact) || !ReferenceEquals(exact, pair.Item))
                {
                    throw new InvalidOperationException("Standard callback escaped its frozen native work set.");
                }

                Interlocked.Increment(ref started);
                var previous = owner.current.Value;
                var use = owner.host.Graphics!.EnterRoot(root.Scope.Source.Root);
                NativeTimelineRootScopeConnection.Scope? scope = null;
                TimelineUpdateScope? call = null;
                try
                {
                    scope = owner.correspondence.BeginItem(root.Scope, permit, pair.Item, pair.Native);
                    long colorContext;
                    lock (owner.gate)
                    {
                        colorContext = checked(++owner.nextColorContext);
                    }

                    call = new TimelineUpdateScope(owner, scope, colorContext, use, itemRestore: previous)
                    {
                        ItemCompositionRoot = root,
                        ItemResource = pair.Native,
                        PreviewEffectInputs = root.PreviewEffectInputs,
                        CanRecordNativePreviewGraph = canRecordNativePreviewGraph
                    };
                    owner.current.Value = call;
                    // プレビューの直接経路では、アイテムの命令を記録するコンテキストを SDK が所有する。
                    // タイムラインカラースペース用のノードと画素キャプチャーは、それぞれの境界で精度を選ぶ。
                    if (!canRecordNativePreviewGraph)
                    {
                        call.EnterWorkingPrecision();
                    }

                    return new ItemInvocation(this, pair.Native, layer, call);
                }
                catch (Exception primary)
                {
                    Fault(primary, layer);
                    try
                    {
                        if (call is not null)
                        {
                            call.Fault(primary);
                            call.Dispose();
                        }
                        else
                        {
                            scope?.Dispose();
                        }
                    }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    finally { use.Dispose(); owner.current.Value = previous; }
                    throw;
                }
            }
            private sealed class ItemInvocation(ItemBatch batch, object native, int layer, TimelineUpdateScope call) : INativeRootUpdateScope
            {
                private bool completed, closed;
                public void Complete()
                {
                    call.Complete();
                    completed = true;
                }
                public void Fault(Exception cause)
                {
                    call.Fault(cause);
                    batch.Fault(cause, layer);
                }
                public void Dispose()
                {
                    if (closed)
                    {
                        return;
                    }

                    var failures = new List<Exception>();
                    try
                    {
                        call.Dispose();
                        if (completed && call.CompletedItem is { } receipt)
                        {
                            if (!batch.receipts.TryAdd(native, receipt))
                            {
                                throw new InvalidOperationException("Duplicate completed item receipt.");
                            }

                            call.CompletedItem = null;
                        }
                    }
                    catch (Exception error) { failures.Add(error); try { batch.Fault(error, layer); } catch (Exception cleanup) { failures.Add(cleanup); } }
                    try
                    {
                        call.CompletedItem?.Dispose();
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                    call.CompletedItem = null;
                    if (failures.Count != 0)
                    {
                        throw new AggregateException("Item callback and receipt return failed.", failures);
                    }

                    closed = true;
                }
            }
            public void Complete()
            {
                root.Scope.RequireCurrent();
                RequirePermit(null);
                if (receipts.Count != started)
                {
                    throw new InvalidOperationException("Item callbacks did not join a complete native result set.");
                }

                foreach (var native in resources.Keys)
                {
                    if (!receipts.TryGetValue(native, out var receipt))
                    {
                        continue;
                    }

                    owner.ImportItemReceipt(root, receipt, () => RequirePermit(resources[native].Layer));
                }
                if (root.ObserveStaticComposite && receipts.Count == resources.Count)
                {
                    var images = receipts.Values.Select(receipt => receipt.StaticImage).OfType<StaticImageKey>()
                        .OrderBy(image => image.Layer).ToArray();
                    if (images.Length == resources.Count && images.Select(image => image.Layer).Distinct().Count() == images.Length)
                    {
                        root.StaticImages = images;
                    }
                }
                completed = true;
            }
            private void RequirePermit(int? layer)
            {
                if (permit.Rejection is not { } rejection)
                {
                    return;
                }

                var error = new InvalidOperationException($"Parent item admission rejected. Reason={rejection}; ParentFault={permit.ParentToken.FaultReason ?? "none"}.");
                if (permit.RecordFirstRejection())
                {
                    NativeTimelineRootScopeConnection.LogItemUpdateFailure("permit rejected", permit.ParentToken.Frame, layer, error);
                }

                throw error;
            }
            public void Fault(Exception cause) => Fault(cause, null);
            private void Fault(Exception cause, int? layer)
            {
                var retired = NativeOwnerRetiredException.IsRetirement(cause);
                if (!retired)
                {
                    permit.RecordFirstFailure(cause, layer);
                }

                root.Scope.Fault(cause);
                if (!retired && permit.TakeFirstFailureForLog() is { } first)
                {
                    NativeTimelineRootScopeConnection.LogItemUpdateFailure("first failure", permit.ParentToken.Frame, first.Layer, first.Error, first.Thread);
                }
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                root.ItemLoop = null;
                if (!completed)
                {
                    root.Scope.Fault(new InvalidOperationException("Item batch did not complete."));
                }

                var failures = new List<Exception>();
                try
                {
                    permit.Dispose();
                }
                catch (Exception error) { failures.Add(error); }
                foreach (var receipt in receipts.Values)
                {
                    try
                    {
                        receipt.Dispose();
                    }
                    catch (Exception error) { failures.Add(error); }
                }

                if (failures.Count != 0)
                {
                    throw new AggregateException("Item batch ownership return failed.", failures);
                }

                closed = true;
            }
        }
    }
}
