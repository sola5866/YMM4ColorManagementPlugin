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
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains
{
    // 最初の参加処理器が、二組の資源キャッシュを所有する。予約はコールバック内で有効。
    // 保留中の要求と出力は、それぞれ独立した参照を持つ。各組のコンテキスト、キュー、
    // デバイスは、セッションが閉じても、すべての読み取りが終わるまで有効。
    internal sealed class DirectXPointChainSession(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context,
        IFrameUseFactory uses, GpuEncodingProgram canonical, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict) : IDisposable
    {
        private readonly NumericPixelPolicy numericPolicy = numericPolicy;
        private readonly List<Bundle> bundles = [];
        private bool closed;
        internal Task Completion => Task.WhenAll(bundles.Select(b => b.Completion));
        internal static Action<string, int>? ProbeForTests;
        internal static Action<int, ColorEncodingInputCapture, ColorEncodingCandidate>? ConfigureForTests;
        internal static Action<string>? CleanupProbeForTests;
        internal (bool Busy, bool Poisoned, int References, int Stages)[] StateForTests => bundles.Select(b => b.StateForTests).ToArray();
        internal Claim? TryPrepare(IManagedEffectTransaction tx, IReadOnlyList<DirectXPointChainPlan> plans, Action check)
        {
            if (closed || plans.Count is < 2 or > 3 || tx.Input is not DirectXFrameInputLease input
                || !DirectXColorEncodingFrameFactory.CanExecutePointOperation(input.Info))
            {
                return null;
            }

            var h = input.Info;
            if (h.LayoutBounds != h.RasterBounds)
            {
                return null;
            }

            var bundle = bundles.FirstOrDefault(b => !b.Busy && !b.Poisoned);
            if (bundle is null)
            {
                if (bundles.Count >= 2)
                {
                    return null;
                }

                bundle = new(this, identity, context, uses, canonical);
                bundles.Add(bundle);
            }
            return bundle.Prepare(tx, plans, check);
        }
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
                throw new AggregateException("point-chain-cache-close", errors);
            }
        }

        internal sealed class Claim(Bundle bundle, FrameStamp frame, ExecutionContextStamp context, ColorFrameInfo frozen) : IDisposable
        {
            private bool closed; private int next;
            internal IColorFrame Take(IManagedEffectTransaction tx, IColorFrame input, int index)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                tx.Cancellation.ThrowIfCancellationRequested();
                if (index != next || tx.Frame != frame || tx.Context != context || !tx.IsCurrent)
                {
                    throw new InvalidOperationException("point-chain-stage-authority-changed");
                }

                var output = bundle.Issue(tx, input, index, frozen);
                next++;
                return output;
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
            internal ColorEncodingInputCapture? Capture;
            internal ColorEncodingCandidate? Candidate;
            internal ID2D1Effect? Point, ValidationPoint;
            internal ID2D1Image? Graph, ValidationGraph;
            internal object? Key;
            internal string? Kind;
            internal IEnumerable<ComObject> Native() => new ComObject?[] { Point, ValidationPoint, Graph, ValidationGraph }.Where(p => p is { NativePointer: not 0 }).Cast<ComObject>()
                .Concat(Capture?.GetNativeForIsolation() ?? []).Concat(Candidate?.GetNativeForIsolation() ?? []);
            internal void Reset()
            {
                Capture?.RequireRetired();
                Candidate?.RequireRetired();
                Point?.SetInput(0, null!, true);
                ValidationPoint?.SetInput(0, null!, true);
                Graph?.Dispose();
                Graph = null;
                ValidationGraph?.Dispose();
                ValidationGraph = null;
                Capture?.ResetAfterRetirement();
                Candidate?.ResetAfterRetirement();
                Key = null;
            }
            public void Dispose()
            {
                Reset();
                Point?.Dispose();
                Point = null;
                ValidationPoint?.Dispose();
                ValidationPoint = null;
                Candidate?.Dispose();
                Candidate = null;
                Capture?.Dispose();
                Capture = null;
            }
        }
        internal sealed class Bundle
        {
            private static readonly HashSet<Bundle> unknown = [];
            private static readonly Dictionary<DirectXTransformOutputLease, Exception> failedReturns = [];
            private readonly object gate = new();
            private readonly DirectXPointChainSession parent;
            private readonly DirectXFrameIdentityOwner identity;
            private readonly IFrameUseFactory uses;
            private readonly GpuEncodingProgram canonical;
            private readonly ID2D1DeviceContext context;
            private readonly ID3D11Device1 device;
            private readonly ID3D11DeviceContext1 queue;
            private readonly ID2D1Multithread protection;
            private readonly ColorEncodingSlotResources resources = new();
            private readonly List<Stage> stages = [];
            private readonly List<DirectXTransformOutputLease> issued = [];
            private TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private DirectXTransformOutputLease? source;
            private int references, count, operationCount;
            private int[] participantEnds = [];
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
            internal (bool Busy, bool Poisoned, int References, int Stages) StateForTests
            {
                get
                {
                    lock (gate)
                    {
                        return (Busy, Poisoned, references, count);
                    }
                }
            }
            internal Bundle(DirectXPointChainSession parent, DirectXFrameIdentityOwner identity, ID2D1DeviceContext borrowed, IFrameUseFactory uses, GpuEncodingProgram canonical)
            {
                this.parent = parent;
                this.identity = identity;
                this.uses = uses;
                this.canonical = canonical;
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
                        throw new NotSupportedException("point-chain-protected-context-required");
                    }

                    completion.TrySetResult();
                }
                catch
                {
                    protection?.Dispose();
                    queue?.Dispose();
                    device?.Dispose();
                    context.Dispose();
                    throw;
                }
            }
            internal Claim? Prepare(IManagedEffectTransaction tx, IReadOnlyList<DirectXPointChainPlan> plans, Action check)
            {
                lock (gate)
                {
                    if (Busy || Poisoned || disposed || closeRequested)
                    {
                        throw new InvalidOperationException("point-chain-bundle-unavailable");
                    }

                    Busy = true;
                    references = 1;
                    count = plans.Count;
                    operationCount = plans.Sum(p => p.Second is null ? 1 : 2);
                    participantEnds = new int[count];
                    completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                DirectXCompletionMarker? marker = null;
                DirectXNativeConsumerHold? consumer = null;
                DirectXFrameRetirement.Barrier? barrier = null;
                ColorEncodingValidationBatch? batch = null;
                bool supported = false;
                var errors = new List<Exception>();
                Claim? result = null;
                var reservationOwned = true;
                var protectedContext = false;
                void Check()
                {
                    tx.Cancellation.ThrowIfCancellationRequested();
                    check();
                    if (!tx.IsCurrent || !identity.IsCurrent(context))
                    {
                        throw new InvalidOperationException("point-chain-update-changed");
                    }
                }
                try
                {
                    protection.Enter();
                    protectedContext = true;
                    Check();
                    barrier = new((DirectXFrameInputLease)tx.Input);
                    marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                    consumer = DirectXNativeConsumerHold.AcquireManagedInput(tx, marker);
                    marker = null;
                    consumer.BorrowValidated(context, (image, _, surface) =>
                    {
                        var input = (DirectXFrameInputLease)tx.Input;
                        if (surface is null && input.GetValidatedGraph(context, image) is null)
                        {
                            return;
                        }

                        supported = true;
                        source = input.TryCreateValidatedAlias(context, tx.Effect)
                            ?? throw new InvalidOperationException("point-chain-canonical-alias-unavailable");
                        var geometry = new FrameRasterGeometry(input.Info.SemanticBounds, input.Info.DrawingBounds, input.Info.LayoutBounds);
                        batch = new(queue);
                        ID2D1Image? previousSnapshot = null;
                        ID2D1Image publicInput = image;
                        var validation = resources.Acquire(device, identity.Stamp.DeviceGeneration, canonical, ColorEncodingDirection.Decode, true, validationOnly: true, numericPolicy: parent.numericPolicy);
                        var operationIndex = 0;
                        for (var participantIndex = 0; participantIndex < plans.Count; participantIndex++)
                        {
                            var plan = plans[participantIndex];
                            for (var substage = 0; substage < (plan.Second is null ? 1 : 2); substage++)
                            {
                                var operation = substage == 0 ? plan.First : plan.Second!;
                                var i = operationIndex++;
                                Check();
                                while (stages.Count <= i)
                                {
                                    stages.Add(new());
                                }

                                var stage = stages[i];
                                if (stage.Kind is not null && stage.Kind != operation.Kind || stage.Capture is not null && (stage.Capture.Geometry.SemanticBounds != geometry.SemanticBounds
                                    || stage.Capture.Geometry.DrawingBounds != geometry.DrawingBounds || stage.Capture.Geometry.LayoutBounds != geometry.LayoutBounds))
                                {
                                    stage.Dispose();
                                    stages[i] = stage = new();
                                }
                                if (stage.Capture is null)
                                {
                                    stage.Capture = ColorEncodingInputCapture.Create(device, context, geometry);
                                    stage.Capture.BindContextsForReuse(context, queue);
                                }
                                stage.Candidate ??= ColorEncodingCandidate.Create(device, context, geometry.StorageWidth, geometry.StorageHeight);
                                stage.Point ??= operation.Create(context);
                                stage.Kind = operation.Kind;
                                operation.Configure(stage.Point);
                                stage.Point.SetInput(0, publicInput, true);
                                stage.Graph = stage.Point.Output;
                                var bounds = context.GetImageLocalBounds(stage.Graph);
                                if (new FrameBounds(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) != input.Info.DrawingBounds)
                                {
                                    throw new InvalidOperationException("point-chain-geometry-changed");
                                }

                                ID2D1Image validationImage = stage.Graph;
                                if (previousSnapshot is not null)
                                {
                                    stage.ValidationPoint ??= operation.Create(context);
                                    if (stage.Point.NativePointer == stage.ValidationPoint.NativePointer)
                                    {
                                        throw new InvalidOperationException("point-chain-validation-graph-shared");
                                    }

                                    operation.Configure(stage.ValidationPoint);
                                    stage.ValidationPoint.SetInput(0, previousSnapshot, true);
                                    stage.ValidationGraph = stage.ValidationPoint.Output;
                                    validationImage = stage.ValidationGraph;
                                }
                                ConfigureForTests?.Invoke(i, stage.Capture, stage.Candidate);
                                Check();
                                batch.Submit(context, validationImage, stage.Capture, stage.Candidate, validation);
                                stage.Key = plan.Key;
                                ProbeForTests?.Invoke("submitted", i);
                                Check();
                                if (i + 1 < operationCount)
                                {
                                    previousSnapshot = stage.Capture.BorrowQueuedValidationSnapshot(context, queue, stage.Capture.SubmissionEpoch, stage.Candidate, batch)
                                    ?? throw new InvalidOperationException("point-chain-private-snapshot-unavailable");
                                }

                                publicInput = stage.Graph;
                            }
                            participantEnds[participantIndex] = operationIndex - 1;
                        }
                        ProbeForTests?.Invoke("before-complete", operationCount - 1);
                        batch.Complete(tx.Cancellation);
                        Check();
                        ProbeForTests?.Invoke("after-complete", operationCount - 1);
                        // 修復済みビットマップからは、元の遅延グラフの画素値を検証できない。
                        // 完了した予約を返し、通常どおり各段階の境界で検証する。
                        if (stages.Take(operationCount).Any(s => s.Candidate!.RecoveredPixelFlags != 0))
                        {
                            supported = false;
                        }
                    });
                    // 適用条件を満たさない場合も、登録済みの入力利用をすべて閉じる。
                    if (supported)
                    {
                        var tail = stages[operationCount - 1];
                        consumer.Marker.TryCompleteAcceptedSubmission(queue, tail.Candidate!, tail.Capture!);
                    }
                    Prove(consumer);
                    consumer.Dispose();
                    consumer = null;
                    barrier.Dispose();
                    barrier = null;
                    Check();
                    reservationOwned = false;
                    if (!supported)
                    {
                        Release();
                    }
                    else
                    {
                        result = new(this, tx.Frame, tx.Context, tx.Input.Info);
                    }
                }
                catch (Exception primary)
                {
                    closeRequested = true;
                    errors.Add(primary);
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
                    if (reservationOwned)
                    {
                        reservationOwned = false;
                        try
                        {
                            Release();
                        }
                        catch (Exception e) { errors.Add(e); }
                    }
                }
                finally
                {
                    Cleanup("marker", () => marker?.Dispose());
                    Cleanup("barrier", () => barrier?.Dispose());
                    Cleanup("leave", () => { if (protectedContext) { protection.Leave(); } });
                    void Cleanup(string phase, Action release)
                    {
                        try
                        {
                            CleanupProbeForTests?.Invoke(phase);
                        }
                        catch (Exception e) { errors.Add(e); }
                        try
                        {
                            release();
                        }
                        catch (Exception e) { errors.Add(e); }
                    }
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
                if (errors.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();
                }

                if (errors[0] is OperationCanceledException cancelled)
                {
                    throw new OperationCanceledException("point-chain-cancelled-and-cleanup-failed", new AggregateException(errors), cancelled.CancellationToken);
                }

                throw new AggregateException("point-chain-preparation-failed", errors);
            }
            internal DirectXTransformOutputLease Issue(IManagedEffectTransaction tx, IColorFrame input, int index, ColorFrameInfo frozen)
            {
                lock (gate)
                {
                    if (Poisoned || !Busy || disposed || (uint)index >= (uint)count)
                    {
                        throw new InvalidOperationException("point-chain-stage-retired");
                    }

                    var h = input.Info;
                    var stage = stages[participantEnds[index]];
                    if (tx.Frame != frozen.Frame || tx.Context != frozen.Context || !identity.IsCurrent(context) || !tx.IsCurrent
                        || h.SemanticBounds != frozen.SemanticBounds || h.DrawingBounds != frozen.DrawingBounds || h.LayoutBounds != frozen.LayoutBounds
                        || h.RasterBounds != frozen.RasterBounds || h.Storage != frozen.Storage || !h.PixelEncoding.IsCanonical
                        || input is not DirectXTransformOutputLease native || !native.IsIssuedBy(identity, context))
                    {
                        throw new InvalidOperationException("point-chain-stage-input-changed");
                    }

                    using var image = native.RetainNativeImage(context);
                    using var expected = index == 0 ? source!.RetainNativeImage(context) : stages[participantEnds[index - 1]].Graph!.QueryInterface<ID2D1Image>();
                    if (image.NativePointer != expected.NativePointer)
                    {
                        throw new InvalidOperationException("point-chain-stage-graph-changed");
                    }

                    using var marker = DirectXCompletionMarker.Acquire(identity, context, reuseResources: true);
                    if (!marker.TryCompleteAcceptedSubmission(queue, stage.Candidate!, stage.Capture!))
                    {
                        throw new InvalidOperationException("point-chain-stage-proof-stale");
                    }

                    var proof = DirectXValidatedGraph.TryCreate(stage.Candidate!, stage.Graph!, h, stage.Capture)
                        ?? throw new InvalidOperationException("point-chain-stage-numerical-proof-stale");
                    IColorFrame? owned = input.Retain();
                    var storage = new StorageReference(this);
                    references++;
                    DirectXTransformOutputLease? result = null;
                    try
                    {
                        result = DirectXTransformOutputLease.Create(identity, context, stage.Graph!, stage.Graph!, resource => new(tx.Frame, h.Binding, tx.Context, resource,
                            FrameStage.CanonicalWorking, h.Encoding, h.PixelFormat, ImageTransport.DeferredGraph, h.Precision, null, h.IsPremultiplied, false, false,
                            h.SemanticBounds, h.DrawingBounds, h.LayoutBounds, h.RasterBounds, h.Storage, "native-point-chain-validated-graph", h.Metadata, tx.Effect, ColorEncoding.Canonical),
                            uses, marker, [owned], storage, null, proof);
                        owned = null;
                        issued.Add(result);
                        return result;
                    }
                    catch (Exception primary)
                    {
                        var errors = new List<Exception> { primary };
                        try
                        {
                            owned?.Dispose();
                        }
                        catch (Exception e) { errors.Add(e); }
                        try
                        {
                            storage.Dispose();
                        }
                        catch (Exception e) { errors.Add(e); }
                        if (errors.Count == 1)
                        {
                            throw;
                        }

                        throw new AggregateException("point-chain-stage-admission-failed", errors);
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
                            }
                            finally { protection.Leave(); }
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
                            catch (Exception error) { lock (failedReturns) { failedReturns[old] = error; } throw; }
                        }
                        else
                        {
                            try
                            {
                                old?.Dispose();
                            }
                            catch (Exception error) { if (old is not null) { lock (failedReturns) { failedReturns[old] = error; } } throw; }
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
                    catch (Exception primary)
                    {
                        try
                        {
                            Poison();
                        }
                        catch (Exception isolation) { completion.TrySetException(new AggregateException(primary, isolation)); throw; }
                        completion.TrySetException(primary);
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
                catch (Exception error) { lock (failedReturns) { failedReturns[old] = error; } done.TrySetException(error); }
            }
            private IEnumerable<ComObject> Native() => new ComObject[] { context, device, queue, protection }.Where(p => p.NativePointer != 0)
                .Concat(resources.GetNativeForIsolation()).Concat(stages.SelectMany(s => s.Native()));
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
                    NativeResourceIsolation.Retain(Native());
                    lock (unknown)
                    {
                        unknown.Add(this);
                    }
                    // 並行するネイティブ呼び出しが終了するまでラッパーを保持する。
                    // 異常が起きた予約は、プール内で変更も破棄も行わない。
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

                CleanupProbeForTests?.Invoke("idle");
                foreach (var stage in stages)
                {
                    stage.Dispose();
                }

                resources.Dispose();
                protection.Dispose();
                queue.Dispose();
                device.Dispose();
                context.Dispose();
                disposed = true;
            }
            private static void Prove(DirectXNativeConsumerHold consumer)
            {
                if (consumer.Enqueue(consumer.Info.Context) != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("point-chain-input-query-rejected");
                }

                var timer = Stopwatch.StartNew();
                CompositeFrameStatus result;
                while ((result = consumer.Poll(consumer.Info.Context)) == CompositeFrameStatus.Busy)
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("point-chain-input-query-pending");
                    }

                    Thread.Yield();
                }
                if (result != CompositeFrameStatus.Success)
                {
                    throw new InvalidOperationException("point-chain-input-query-failed-" + result);
                }
            }
        }
    }
}
