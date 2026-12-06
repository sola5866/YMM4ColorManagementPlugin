using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Diagnostics;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Direct3D11;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains
{
    // 最初の既存処理器のセッションが、上限二件の予約を所有する。
    // 各段はこの処理器の既存の RGB 待機容量枠を使う。
    // 予約を増やすために、利用中や GPU 完了待ちのフレームを追い出さない。
    internal sealed class DirectXRgbPointChainSession : IDisposable
    {
        private readonly DirectXFrameIdentityOwner identity;
        private readonly ID2D1DeviceContext context;
        private readonly IFrameUseFactory uses;
        private readonly NumericPixelPolicy policy;
        internal DirectXRgbPointChainSession(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, IFrameUseFactory uses, NumericPixelPolicy policy)
        {
            this.identity = identity;
            this.context = context;
            this.uses = uses;
            this.policy = policy;
        }
        private readonly List<Bundle> bundles = [];
        private bool closed;
        internal Task Completion => Task.WhenAll(bundles.Select(b => b.Completion));
        internal static Action<string, int>? ProbeForTests;
        internal static Action<int, ColorEncodingCandidate>? ConfigureForTests;
        internal Claim? TryPrepare(IManagedEffectTransaction tx, IReadOnlyList<DirectXRgbPointChainPlan> plans,
            DirectXStaticEffectOutputCache.Budget budget, Action check)
        {
            if (closed || plans.Count is < 2 or > 3
                || tx.Input is not DirectXFrameInputLease || plans.Any(p => p.Execution.IsAlias || p.Execution.Materialize
                    || p.Execution.Program is null || p.Execution.NumericPolicy != policy || p.Execution.Format != PixelFormat.Rgba32Float
                    || p.Execution.Source.RgbSemantics?.Luminance != RgbLuminanceState.Absolute))
            {
                return null;
            }

            var h = tx.Input.Info;
            if (h.PixelFormat != PixelFormat.Rgba32Float || h.Precision != DrawPrecision.Float32 || h.SemanticBounds != h.RasterBounds
                || h.DrawingBounds != h.RasterBounds || h.LayoutBounds != h.RasterBounds)
            {
                ProbeForTests?.Invoke($"bounds-declined semantic={h.SemanticBounds} drawing={h.DrawingBounds} layout={h.LayoutBounds} raster={h.RasterBounds}", -1);
                return null;
            }
            // 独立した FP32 出力は、最初の処理器が持つ待機容量枠にすべて収める。
            // 収まらない場合に一括処理を選ぶと毎フレームの確保が発生するため、
            // 処理器ごとの通常プールで完了済み出力を再利用する。
            if (!FitsRetentionBudget(h.Storage, plans.Count, budget, identity.MemoryBudget))
            {
                ProbeForTests?.Invoke("retention-capacity-declined", -1);
                return null;
            }
            var expected = h;
            foreach (var plan in plans)
            {
                if (!SameSource(expected, plan.Execution.Source) || plan.Execution.Request is not { } request)
                {
                    return null;
                }

                expected = plan.Execution.Info(expected.Resource, expected.Effect ?? tx.Effect, request.DrawingBounds, request.RasterBounds, request.Storage);
            }
            bundles.RemoveAll(b => b.IsDisposed);
            var bundle = bundles.FirstOrDefault(b => b.CanPrepare);
            if (bundle is null)
            {
                if (bundles.Count >= 2)
                {
                    return null;
                }

                bundle = new(this, identity, context, uses, policy);
                bundles.Add(bundle);
            }
            return bundle.Prepare(tx, plans, budget, check);
        }
        internal static bool FitsRetentionBudget(StorageDimensions storage, int count, DirectXStaticEffectOutputCache.Budget budget, IGpuResourceMemoryBudget? capacity = null)
            => count is >= 2 and <= 3 && storage.Width > 0 && storage.Height > 0
                && checked(((long)storage.Width * storage.Height * 16 + 8) * count) <= budget.ByteLimitFor(capacity);
        internal static bool SameSource(ColorFrameInfo a, ColorFrameInfo b)
            => a.Frame == b.Frame && a.Context == b.Context && a.Binding == b.Binding && a.Stage == b.Stage && a.PixelEncoding.Equals(b.PixelEncoding)
                && a.Encoding == b.Encoding && a.RgbSemantics == b.RgbSemantics && a.PixelFormat == b.PixelFormat && a.Precision == b.Precision
                && a.IsPremultiplied == b.IsPremultiplied && a.SemanticBounds == b.SemanticBounds && a.DrawingBounds == b.DrawingBounds
                && a.LayoutBounds == b.LayoutBounds && a.RasterBounds == b.RasterBounds && a.Storage == b.Storage
                && a.Metadata.Count == b.Metadata.Count && a.Metadata.All(p => b.Metadata.TryGetValue(p.Key, out var v) && v == p.Value);
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            var errors = new List<Exception>();
            foreach (var b in bundles)
            {
                try
                {
                    b.Close();
                }
                catch (Exception e) { errors.Add(e); }
            }

            if (errors.Count > 0)
            {
                throw new AggregateException("rgb-chain-close", errors);
            }
        }
        internal sealed class Claim(Bundle bundle, FrameStamp frame, ExecutionContextStamp context) : IDisposable
        {
            private int next; private bool closed;
            internal IColorFrame Take(IManagedEffectTransaction tx, IColorFrame input, int index)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                tx.Cancellation.ThrowIfCancellationRequested();
                if (index != next || tx.Frame != frame || tx.Context != context || !tx.IsCurrent)
                {
                    throw new InvalidOperationException("rgb-chain-stage-authority-changed");
                }

                var result = bundle.Issue(tx, input, index);
                next++;
                return result;
            }
            public void Dispose()
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                bundle.Release();
            }
        }
        private sealed class Stage : IDisposable
        {
            internal readonly ColorEncodingSlotResources Resources = new();
            internal ColorEncodingInputCapture? Position;
            internal ColorEncodingCandidate? Candidate;
            internal ID2D1Image? Graph;
            internal DirectXRgbPointChainPlan? Plan;
            internal DirectXStaticEffectOutputCache.Budget? Budget;
            internal IGpuResourceMemoryBudget? Capacity;
            internal DirectXStaticEffectOutputCache.Budget.Claim? Charge;
            internal IEnumerable<ComObject> Native() => Resources.GetNativeForIsolation().Concat(Position?.GetNativeForIsolation() ?? [])
                .Concat(Candidate?.GetNativeForIsolation() ?? []).Concat(Graph is { NativePointer: not 0 } ? new ComObject[] { Graph } : []);
            internal void Reset()
            {
                Candidate?.RequireRetired();
                Position?.RequireRetired();
                Graph?.Dispose();
                Graph = null;
                Position?.ResetAfterRetirement();
                Position?.ClearRgbRetiredReferences();
                Candidate?.ResetAfterRetirement();
                Candidate?.ClearRgbRetiredSource();
                Plan = null;
            }
            internal void RetainWithinBudget()
            {
                if (Candidate is null)
                {
                    return;
                }

                var bytes = Candidate.RgbRetainedBytes + (Position?.RgbRetainedBytes ?? 0);
                if (Charge is not null ? Charge.TryResize(bytes) : Budget!.TryAcquireBytes(bytes, out Charge, Capacity))
                {
                    return;
                }

                Candidate.Dispose();
                Candidate = null;
                Position?.Dispose();
                Position = null;
                Charge?.Complete();
                Charge = null;
            }
            public void Dispose()
            {
                Reset();
                Candidate?.Dispose();
                Candidate = null;
                Position?.Dispose();
                Position = null;
                Resources.Dispose();
                Charge?.Complete();
                Charge = null;
            }
        }
        internal sealed class Bundle
        {
            internal bool IsDisposed
            {
                get
                {
                    lock (gate)
                    {
                        return disposed;
                    }
                }
            }
            internal bool CanPrepare
            {
                get
                {
                    lock (gate)
                    {
                        return !Busy && !Poisoned && !disposed && !closeRequested;
                    }
                }
            }
            private static readonly HashSet<Bundle> isolated = [];
            private static readonly Dictionary<DirectXTransformOutputLease, Exception> failedReturns = [];
            private readonly object gate = new();
            private readonly DirectXRgbPointChainSession parent;
            private readonly DirectXFrameIdentityOwner identity;
            private readonly IFrameUseFactory uses;
            private readonly NumericPixelPolicy policy;
            private readonly ID2D1DeviceContext context;
            private readonly ID3D11Device1 device;
            private readonly ID3D11DeviceContext1 queue;
            private readonly ID2D1Multithread protection;
            private readonly List<Stage> stages = [];
            private readonly List<DirectXTransformOutputLease> issued = [];
            private DirectXTransformOutputLease? source;
            private DirectXCompletionMarker? producer;
            private TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int references, count;
            private bool closeRequested, disposed;
            internal bool Busy
            {
                get; private set;
            }
            internal bool Poisoned
            {
                get; private set;
            }
            internal Task Completion => completion.Task;
            internal Bundle(DirectXRgbPointChainSession parent, DirectXFrameIdentityOwner identity, ID2D1DeviceContext borrowed, IFrameUseFactory uses, NumericPixelPolicy policy)
            {
                this.parent = parent;
                this.identity = identity;
                this.uses = uses;
                this.policy = policy;
                context = identity.RetainContext(borrowed);
                try
                {
                    using var d2d = context.Device;
                    using var d2d2 = d2d.QueryInterface<ID2D1Device2>();
                    using var dxgi = d2d2.DxgiDevice;
                    device = dxgi.QueryInterface<ID3D11Device1>();
                    queue = device.ImmediateContext.QueryInterface<ID3D11DeviceContext1>();
                    using var factory = context.Factory;
                    protection = factory.QueryInterface<ID2D1Multithread>();
                    using var d3d = queue.QueryInterface<ID3D11Multithread>();
                    if (!protection.MultithreadProtected || !d3d.GetMultithreadProtected())
                    {
                        throw new NotSupportedException("rgb-chain-protected-context-required");
                    }

                    completion.TrySetResult();
                }
                catch { protection?.Dispose(); queue?.Dispose(); device?.Dispose(); context.Dispose(); throw; }
            }
            internal Claim? Prepare(IManagedEffectTransaction tx, IReadOnlyList<DirectXRgbPointChainPlan> plans,
                DirectXStaticEffectOutputCache.Budget budget, Action membership)
            {
                lock (gate)
                {
                    if (Busy || Poisoned || disposed || closeRequested)
                    {
                        throw new InvalidOperationException("rgb-chain-bundle-unavailable");
                    }

                    Busy = true;
                    references = 1;
                    count = plans.Count;
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                DirectXCompletionMarker? marker = null;
                DirectXNativeConsumerHold? consumer = null;
                DirectXFrameRetirement.Barrier? barrier = null;
                ColorEncodingRgbBatch? batch = null;
                var entered = false;
                var supported = false;
                var reservation = true;
                Claim? result = null;
                var errors = new List<Exception>();
                void Check()
                {
                    tx.Cancellation.ThrowIfCancellationRequested();
                    membership();
                    if (!tx.IsCurrent)
                    {
                        throw new InvalidOperationException("rgb-chain-update-changed");
                    }

                    identity.RequireHealthyDevice(context);
                }
                try
                {
                    protection.Enter();
                    entered = true;
                    ProbeForTests?.Invoke("entered", -1);
                    Check();
                    var input = (DirectXFrameInputLease)tx.Input;
                    barrier = new(input);
                    marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                    consumer = DirectXNativeConsumerHold.AcquireManagedInput(tx, marker);
                    marker = null;
                    consumer.BorrowValidatedRetiringFailure(context, (image, _, surface) =>
                    {
                        if (surface is null)
                        {
                            ProbeForTests?.Invoke("validated-surface-unavailable", -1);
                            return;
                        }
                        source = input.TryCreateValidatedFormatAlias(context, tx.Effect) ?? throw new InvalidOperationException("rgb-chain-input-alias-unavailable");
                        var geometry = new FrameRasterGeometry(input.Info.SemanticBounds, input.Info.DrawingBounds, input.Info.LayoutBounds);
                        batch = new(queue);
                        for (var i = 0; i < count; i++)
                        {
                            Check();
                            while (stages.Count <= i)
                            {
                                stages.Add(new());
                            }

                            var stage = stages[i];
                            // 出力を再利用すると稼働状態に戻る。利用を終えて待機しているときに限り
                            // キャッシュ容量枠を計上する。
                            stage.Charge?.Complete();
                            stage.Charge = null;
                            if (stage.Position is not null && (stage.Position.Geometry.SemanticBounds != geometry.SemanticBounds
                                || stage.Position.Geometry.DrawingBounds != geometry.DrawingBounds || stage.Position.Geometry.LayoutBounds != geometry.LayoutBounds
                                || !ReferenceEquals(stage.Budget, budget)))
                            {
                                stage.Dispose();
                                stages[i] = stage = new();
                            }
                            stage.Budget = budget;
                            stage.Capacity = identity.MemoryBudget;
                            stage.Plan = plans[i];
                            if (stage.Position is null)
                            {
                                stage.Position = ColorEncodingInputCapture.Create(device, context, geometry, identity);
                                stage.Position.BindContextsForReuse(context, queue);
                            }
                            stage.Candidate ??= ColorEncodingCandidate.Create(device, context, geometry.StorageWidth, geometry.StorageHeight, knownIdentity: identity, pixelFormat: PixelFormat.Rgba32Float);
                            ConfigureForTests?.Invoke(i, stage.Candidate);
                            Check();
                            var execution = plans[i].Execution;
                            var resources = stage.Resources.Acquire(device, identity.Stamp.DeviceGeneration, execution.Program!, execution.Direction,
                                numericPolicy: policy, numericStorage: ColorEncodingNumericStorage.Rgb32);
                            if (i == 0)
                            {
                                surface.SubmitRgbTo(batch, stage.Candidate, resources);
                            }
                            else
                            {
                                batch.SubmitNext(stage.Candidate, resources);
                            }

                            ProbeForTests?.Invoke("submitted", i);
                            Check();
                        }
                        ProbeForTests?.Invoke("before-complete", count - 1);
                        batch.Complete(tx.Cancellation);
                        Check();
                        ProbeForTests?.Invoke("after-complete", count - 1);
                        for (var i = 0; i < count; i++)
                        {
                            var stage = stages[i];
                            stage.Position!.PreparePositionOnly(context, queue);
                            stage.Position.PositionOutput(context, queue, stage.Candidate!.Image, tx.Cancellation);
                            stage.Graph = stage.Position.PositionedImage.QueryInterface<ID2D1Image>();
                            Check();
                        }
                        supported = true;
                    }, () => { Prove(consumer!); consumer!.Dispose(); consumer = null; });
                    // 実際のキューのクエリで、入力の利用と完了した全計算出力の処理範囲を覆う。
                    // 完了判定には、この経路で実際に発行したクエリを使う。
                    producer = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                    using (var submission = producer.BeginSubmissionBatch(identity.Stamp))
                    {
                        if (consumer.Enqueue(consumer.Info.Context, submission) != CompositeFrameStatus.Success
                            || producer.Enqueue(identity.Stamp, submission) != CompositeFrameStatus.Success)
                        {
                            throw new InvalidOperationException("rgb-chain-marker-enqueue-rejected");
                        }

                        submission.Submit();
                        Poll(() => producer.Poll(identity.Stamp));
                        Poll(() => consumer.Poll(consumer.Info.Context));
                    }
                    consumer.Dispose();
                    consumer = null;
                    barrier.Dispose();
                    barrier = null;
                    Check();
                    if (supported)
                    {
                        reservation = false;
                        result = new(this, tx.Frame, tx.Context);
                    }
                }
                catch (Exception error)
                {
                    closeRequested = true;
                    errors.Add(error);
                    try
                    {
                        batch?.Complete(CancellationToken.None);
                    }
                    catch (Exception e) { errors.Add(e); }
                    try
                    {
                        if (consumer is not null)
                        {
                            Prove(consumer);
                            consumer.Dispose();
                            consumer = null;
                        }
                    }
                    catch (Exception e) { errors.Add(e); }
                    try
                    {
                        if (consumer is not null)
                        {
                            consumer.RequestHandoff();
                            consumer = null;
                        }
                    }
                    catch (Exception e) { errors.Add(e); }
                }
                finally
                {
                    try
                    {
                        marker?.Dispose();
                    }
                    catch (Exception e) { errors.Add(e); }
                    try
                    {
                        barrier?.Dispose();
                    }
                    catch (Exception e) { errors.Add(e); }
                    try
                    {
                        if (entered)
                        {
                            protection.Leave();
                        }
                    }
                    catch (Exception e) { errors.Add(e); }
                }
                // 返却すると、この資源一式と保護用ラッパーが破棄される場合がある。
                // 返却前に外側のネイティブロックを解除しておく。
                if (reservation)
                {
                    reservation = false;
                    try
                    {
                        Release();
                    }
                    catch (Exception e) { errors.Add(e); }
                }
                if (errors.Count == 0)
                {
                    return result;
                }

                try
                {
                    result?.Dispose();
                }
                catch (Exception e) { errors.Add(e); }
                DirectXEffectSession.Throw(errors, tx.Cancellation);
                return null;
            }
            internal DirectXTransformOutputLease Issue(IManagedEffectTransaction tx, IColorFrame input, int index)
            {
                lock (gate)
                {
                    if (Poisoned || !Busy || disposed || (uint)index >= (uint)count || !tx.IsCurrent || tx.Context != identity.Stamp)
                    {
                        throw new InvalidOperationException("rgb-chain-stage-retired");
                    }

                    var stage = stages[index];
                    var prepared = stage.Plan!.Execution;
                    if (!SameSource(input.Info, prepared.Source) || input is not DirectXTransformOutputLease native || !native.IsIssuedBy(identity, context))
                    {
                        throw new InvalidOperationException("rgb-chain-stage-input-changed");
                    }

                    using var image = native.RetainNativeImage(context);
                    using var expected = index == 0 ? source!.RetainNativeImage(context) : stages[index - 1].Graph!.QueryInterface<ID2D1Image>();
                    if (image.NativePointer != expected.NativePointer)
                    {
                        throw new InvalidOperationException("rgb-chain-stage-image-changed");
                    }

                    var surface = DirectXValidatedSurface.TryCreate(stage.Position!, stage.Candidate!, stage.Graph!) ?? throw new InvalidOperationException("rgb-chain-surface-proof-stale");
                    IColorFrame? owned = input.Retain();
                    var storage = new StorageReference(this);
                    references++;
                    DirectXTransformOutputLease? output = null;
                    try
                    {
                        var request = prepared.Request!;
                        output = DirectXTransformOutputLease.Create(identity, context, stage.Graph!, stage.Graph!,
                            resource => prepared.Info(resource, tx.Effect, request.DrawingBounds, request.RasterBounds, request.Storage), uses, producer!, [owned], storage, surface);
                        owned = null;
                        if (!tx.IsCurrent || !identity.IsCurrent(context))
                        {
                            throw new InvalidOperationException("rgb-chain-stage-authority-changed-after-acquisition");
                        }

                        issued.Add(output);
                        return output;
                    }
                    catch (Exception error)
                    {
                        var errors = new List<Exception> { error };
                        DirectXEffectSession.Return(output, errors);
                        DirectXEffectSession.Return(owned, errors);
                        if (output is null)
                        {
                            DirectXEffectSession.Return(storage, errors);
                        }

                        DirectXEffectSession.Throw(errors, tx.Cancellation);
                        return null!;
                    }
                }
            }
            private sealed class StorageReference(Bundle bundle) : IDirectXFrameNativeStorage
            {
                private int closed;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref closed, 1) == 0)
                    {
                        bundle.Release();
                    }
                }
                public void Isolate()
                {
                    if (Interlocked.Exchange(ref closed, 1) != 0)
                    {
                        return;
                    }

                    try
                    {
                        bundle.Poison();
                    }
                    finally { bundle.Release(); }
                }
            }
            internal void Release()
            {
                lock (gate)
                {
                    if (--references != 0)
                    {
                        return;
                    }

                    try
                    {
                        if (!Poisoned)
                        {
                            protection.Enter();
                            try
                            {
                                foreach (var stage in stages)
                                {
                                    stage.Reset();
                                }

                                foreach (var stage in stages)
                                {
                                    stage.RetainWithinBudget();
                                }
                            }
                            finally { protection.Leave(); }
                            producer?.Dispose();
                            producer = null;
                        }
                        var old = source;
                        source = null;
                        issued.Clear();
                        Busy = false;
                        if (Poisoned && old is not null)
                        {
                            try
                            {
                                old.RequestHandoff();
                                _ = ReturnUnknown(old, completion);
                            }
                            catch (Exception e) { lock (failedReturns) { failedReturns[old] = e; } throw; }
                        }
                        else
                        {
                            try
                            {
                                old?.Dispose();
                            }
                            catch (Exception e) { if (old is not null) { lock (failedReturns) { failedReturns[old] = e; } } throw; }
                        }

                        if (closeRequested || parent.closed)
                        {
                            DisposeIdle();
                        }

                        if (!Poisoned || old is null)
                        {
                            completion.TrySetResult();
                        }
                    }
                    catch (Exception error)
                    {
                        try
                        {
                            Poison();
                        }
                        catch (Exception failure) { completion.TrySetException(new AggregateException(error, failure)); throw; }
                        completion.TrySetException(error);
                        throw;
                    }
                }
            }
            private static async Task ReturnUnknown(DirectXTransformOutputLease old, TaskCompletionSource done)
            {
                try
                {
                    await old.CpuClosure.ConfigureAwait(false);
                    await old.HandoffCompletion.ConfigureAwait(false);
                    old.Dispose();
                    await old.CleanupCompletion.ConfigureAwait(false);
                    done.TrySetResult();
                }
                catch (Exception e) { lock (failedReturns) { failedReturns[old] = e; } done.TrySetException(e); }
            }
            private void Poison()
            {
                lock (gate)
                {
                    if (Poisoned)
                    {
                        return;
                    }

                    Poisoned = true;
                    closeRequested = true;
                    foreach (var stage in stages)
                    {
                        stage.Charge?.Fail(new InvalidOperationException("rgb-chain-completion-unknown"));
                    }

                    NativeResourceIsolation.Retain(new ComObject[] { context, device, queue, protection }.Where(x => x.NativePointer != 0).Concat(stages.SelectMany(s => s.Native())));
                    foreach (var stage in stages)
                    {
                        stage.Candidate?.IsolateMemory();
                        stage.Position?.IsolateMemory();
                        stage.Resources.IsolateMemory();
                    }
                    producer?.Abandon();
                    lock (isolated)
                    {
                        isolated.Add(this);
                    }

                    foreach (var output in issued.ToArray())
                    {
                        output.RequestHandoff();
                    }

                    source?.RequestHandoff();
                }
            }
            internal void Close()
            {
                lock (gate)
                {
                    closeRequested = true;
                    if (!Busy)
                    {
                        DisposeIdle();
                    }
                }
            }
            private void DisposeIdle()
            {
                if (disposed || Poisoned)
                {
                    return;
                }

                foreach (var stage in stages)
                {
                    stage.Dispose();
                }

                producer?.Dispose();
                producer = null;
                protection.Dispose();
                queue.Dispose();
                device.Dispose();
                context.Dispose();
                disposed = true;
            }
            private static void Poll(Func<CompositeFrameStatus> poll)
            {
                var timer = Stopwatch.StartNew();
                CompositeFrameStatus status;
                while ((status = poll()) == CompositeFrameStatus.Busy)
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("rgb-chain-completion-pending");
                    }

                    Thread.Yield();
                }
                if (status != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("rgb-chain-completion-" + status);
                }
            }
            private static void Prove(DirectXNativeConsumerHold consumer)
            {
                if (consumer.Enqueue(consumer.Info.Context) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("rgb-chain-source-query-rejected");
                }

                Poll(() => consumer.Poll(consumer.Info.Context));
            }
        }
    }
}
