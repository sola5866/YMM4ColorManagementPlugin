using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using SharpGen.Runtime;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership
{
    /// <summary>ネイティブ資源と入力の寿命を独立して保持します。評価権限、プールやクエリの所有権は持ちません。
    /// 出力元がストレージを引き続き所有し、自ら発行した処理の完了を確認します。</summary>
    internal sealed class DirectXFrameInputLease : IColorFrame, IRetirementHandoff
    {
        private readonly object gate = new();
        private readonly Aggregate aggregate;
        private bool disposed;
        private DirectXFrameInputLease(Aggregate aggregate)
        {
            this.aggregate = aggregate;
        }
        public ColorFrameInfo Info
        {
            get
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    return aggregate.Info;
                }
            }
        }
        public IColorFrame Retain()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var reference = new DirectXFrameInputLease(aggregate);
                aggregate.Retain();
                return reference;
            }
        }
        public void Dispose() => DisposeAndRequiresHandoff();
        internal bool DisposeAndRequiresHandoff()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return aggregate.HandoffRequested;
                }

                disposed = true;
            }
            return aggregate.Release();
        }
        internal bool HandoffRequested => aggregate.HandoffRequested;
        internal void BeginConsumerCall() => aggregate.BeginBorrow();
        internal bool TryBeginConsumerCall() => aggregate.TryBeginBorrow();
        internal void EndConsumerCall() => aggregate.EndBorrow();
        public Task CpuClosure => aggregate.Cpu.Task;
        public Task HandoffCompletion => aggregate.Handoff.Task;
        public void RequestHandoff() => aggregate.RequestHandoff();
        internal static ExecutionContextStamp ContextStamp(ID2D1DeviceContext context, long generation)
        {
            ArgumentNullException.ThrowIfNull(context);
            using var device = context.Device;
            using var device2 = device.QueryInterface<ID2D1Device2>();
            using var dxgi = device2.DxgiDevice;
            using var d3d = dxgi.QueryInterface<ID3D11Device1>();
            using var queue = d3d.ImmediateContext;
            return new(context.NativePointer.ToInt64(), d3d.NativePointer.ToInt64(), queue.NativePointer.ToInt64(), generation);
        }
        internal static DirectXFrameInputLease Acquire(IColorFrame borrowedProducer, DirectXFramePayload payload, ID2D1DeviceContext context,
            DirectXCompletionMarker? completedProducer = null)
        {
            ArgumentNullException.ThrowIfNull(borrowedProducer);
            ArgumentNullException.ThrowIfNull(payload);
            var header = borrowedProducer.Info;
            if (header.Context != payload.Owner.Stamp || header.Resource != payload.Resource || !payload.IsCurrent(context))
            {
                throw new InvalidOperationException("Native input context or image is not live and exact.");
            }

            if (completedProducer is not null && (completedProducer.Stamp != header.Context ||
                completedProducer.Poll(header.Context) != CompositeFrameStatus.Success))
            {
                throw new InvalidOperationException("Completed input requires matching actual producer query proof.");
            }

            var aggregate = new Aggregate(header, payload, completedProducer is not null);
            try
            {
                payload.RetainNative(context, out aggregate.Image, out aggregate.Layout);
                aggregate.Producer = FrameBorrow.RetainExact(borrowedProducer);
                aggregate.Upstream = aggregate.Producer as IRetirementHandoff ?? throw new InvalidOperationException("Native producer has no retirement handoff.");
                if (completedProducer is not null && !aggregate.Upstream.CpuClosure.IsCompletedSuccessfully)
                {
                    throw new InvalidOperationException("Completed input requires closed producer CPU admission.");
                }

                if (!FrameBorrow.Matches(header, aggregate.Producer.Info) || !FrameBorrow.Matches(header, borrowedProducer.Info)
                    || !payload.IsCurrent(context))
                {
                    throw new InvalidOperationException("Native input changed during acquisition.");
                }

                aggregate.Acquired = true;
                return new(aggregate);
            }
            catch (Exception failure)
            {
                try
                {
                    aggregate.Release();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal DirectXTransformOutputLease? TryCreateValidatedAlias(ID2D1DeviceContext context, EffectExecutionStamp effect, bool allowCstOwned = false)
        {
            using var held = (DirectXFrameInputLease)Retain();
            _ = RequireEnvironment(context);
            var output = ((DirectXTransformOutputLease)aggregate.Producer!).TryCreateValidatedAlias(context, aggregate.Info, effect, allowCstOwned);
            try
            {
                if (output is not null)
                {
                    aggregate.AcknowledgeMetadataOnly();
                }

                return output;
            }
            catch (Exception failure)
            {
                try
                {
                    output?.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal DirectXTransformOutputLease? TryCreateValidatedFormatAlias(ID2D1DeviceContext context, EffectExecutionStamp effect)
        {
            _ = RequireEnvironment(context);
            var output = ((DirectXTransformOutputLease)aggregate.Producer!).TryCreateValidatedFormatAlias(context, aggregate.Info, effect);
            try
            {
                if (output is not null)
                {
                    aggregate.AcknowledgeMetadataOnly();
                }

                return output;
            }
            catch (Exception failure)
            {
                try
                {
                    output?.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal IColorFrame RetainProducer()
        {
            using var held = Retain();
            return FrameBorrow.RetainExact(aggregate.Producer!);
        }
        internal object RegisterNativeConsumer() => aggregate.RegisterNativeConsumer();
        // ネイティブ評価の前に取り消した入力だけを、未使用として返せる。
        // 登録した利用や未追跡のネイティブ利用には、対応するクエリで完了確認が必要。
        internal void AcknowledgeMetadataOnly() => aggregate.AcknowledgeMetadataOnly();
        internal bool SharesAggregate(DirectXFrameInputLease other) => ReferenceEquals(aggregate, other.aggregate);
        internal ID2D1DeviceContext RetainIssuedContext()
        {
            using var held = (DirectXFrameInputLease)Retain();
            var context = aggregate.Payload.Owner.RetainContext();
            try
            {
                _ = RequireEnvironment(context);
                return context;
            }
            catch (Exception primary) { try { context.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
        }
        // 静的出力が見つかった場合、この入力の画素は評価していない。
        // この判定では、登録済みまたは未追跡のネイティブ利用を完了扱いにしない。
        internal void AcknowledgeStaticReuseMetadata(ID2D1DeviceContext context, ColorFrameInfo frozen)
        {
            using var held = Retain();
            _ = RequireEnvironment(context);
            if (!FrameBorrow.Matches(frozen, Info))
            {
                throw new InvalidOperationException("Static reuse metadata input changed.");
            }

            aggregate.AcknowledgeMetadataOnly();
        }
        internal (DirectXFrameIdentityOwner Identity, IFrameUseFactory Uses) RequireEnvironment(ID2D1DeviceContext context)
        {
            using var held = (DirectXFrameInputLease)Retain();
            var header = held.Info;
            var payload = aggregate.Payload;
            if (!payload.IsCurrent(context) || header.Context != payload.Owner.Stamp || header.Resource != payload.Resource
                || aggregate.Producer is not DirectXTransformOutputLease producer
                || !ReferenceEquals(producer.RequireProducerIdentity(context, header), payload.Owner))
            {
                throw new InvalidOperationException($"Managed input has no matching issued execution environment: context={payload.IsCurrent(context)}, stamp={header.Context == payload.Owner.Stamp}, resource={header.Resource == payload.Resource}, producer={aggregate.Producer?.GetType().FullName}.");
            }

            return (payload.Owner, producer.UseFactory);
        }
        internal bool IsProducedBy(DirectXTransformOutputLease output)
            => aggregate.MatchesProducer(output);
        internal DirectXValidatedSurface? GetValidatedSurface(ID2D1DeviceContext context, ID2D1Image graph)
            => aggregate.IsLive && aggregate.Producer is DirectXTransformOutputLease producer
                ? producer.GetValidatedSurface(context, aggregate.Info, graph) : null;
        internal DirectXCstOwnedGraph? GetCstOwnedGraph(ID2D1DeviceContext context, ID2D1Image graph)
            => aggregate.IsLive && aggregate.Producer is DirectXTransformOutputLease output ? output.GetCstOwnedGraph(context, aggregate.Info, graph) : null;
        internal DirectXValidatedGraph? GetValidatedGraph(ID2D1DeviceContext context, ID2D1Image graph)
            => aggregate.IsLive && aggregate.Producer is DirectXTransformOutputLease producer
                ? producer.GetValidatedGraph(context, aggregate.Info, graph) : null;
        internal bool HasReplayStableGraph(ID2D1DeviceContext context, ID2D1Image graph, bool unconditionalOnly = false)
            => aggregate.IsLive && aggregate.Producer is DirectXTransformOutputLease producer
                && producer.HasReplayStableGraph(context, aggregate.Info, graph, unconditionalOnly);
        internal bool IsIssuedBy(DirectXFrameIdentityOwner owner, ID2D1DeviceContext context)
            => ReferenceEquals(aggregate.Payload.Owner, owner) && aggregate.Payload.IsCurrent(context) && aggregate.IsLive;
        internal bool ProveNativeConsumer(object registration, DirectXCompletionMarker marker)
        {
            if (marker.Stamp != aggregate.Info.Context || marker.Poll(aggregate.Info.Context) != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("Native consumer requires matching actual query proof.");
            }

            return aggregate.ProveNativeConsumer(registration);
        }
        internal void Borrow(ID2D1DeviceContext context, IFrameNativeReadAuthority authority, Action<ID2D1Image, ID2D1Image> callback, object? consumerRegistration = null, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(authority);
            ArgumentNullException.ThrowIfNull(callback);
            using var held = (DirectXFrameInputLease)Retain();
            aggregate.BeginBorrow();
            try
            {
                Check();
                aggregate.RecordNativeUse(consumerRegistration);
                callback(aggregate.Image!, aggregate.Layout!);
                Check();
            }
            finally { aggregate.EndBorrow(); }
            void Check()
            {
                var valid = authority.Frame == aggregate.Info.Frame && authority.Context == aggregate.Info.Context && authority.IsCurrent
                    && aggregate.Payload.IsCurrent(context)
                    && aggregate.IsLive && (aggregate.Producer is not DirectXTransformOutputLease output || output.IsIssuedBy(aggregate.Payload.Owner, context))
                    && FrameBorrow.Matches(aggregate.Info, aggregate.Producer!.Info);
                cancellation.ThrowIfCancellationRequested();
                if (!valid)
                {
                    throw new InvalidOperationException("Native root borrow is stale or differs from the exact CPU read.");
                }
            }
        }
        private sealed class Aggregate(ColorFrameInfo header, DirectXFramePayload payload, bool producerCompleted)
        {
            private static readonly object retentionGate = new();
            private static readonly HashSet<Aggregate> retained = [];
            private readonly object gate = new();
            private int references = 1, borrows, nativeConsumers;
            private bool closed, unknown, releaseStarted, consumerRegistered, untrackedNativeUse, metadataOnly;
            private sealed class Registration(Aggregate owner)
            {
                internal Aggregate Owner { get; } = owner; internal bool Proven;
            }
            private readonly TaskCompletionSource localCpu = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Cpu = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource Handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal ColorFrameInfo Info { get; } = header;
            internal DirectXFramePayload Payload { get; } = payload;
            internal IColorFrame? Producer;
            internal IRetirementHandoff? Upstream;
            internal ID2D1Image? Image, Layout;
            internal bool Acquired;
            internal bool HandoffRequested
            {
                get
                {
                    lock (gate)
                    {
                        return unknown;
                    }
                }
            }
            internal bool IsLive
            {
                get
                {
                    lock (gate)
                    {
                        return !closed && Image is { NativePointer: not 0 } && Layout is { NativePointer: not 0 };
                    }
                }
            }
            internal bool MatchesProducer(DirectXTransformOutputLease output)
            {
                lock (gate)
                {
                    return !closed && Producer is DirectXTransformOutputLease producer && producer.SharesAggregate(output);
                }
            }
            internal void Retain()
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    references = checked(references + 1);
                }
            }
            internal void BeginBorrow()
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    borrows++;
                }
            }
            internal bool TryBeginBorrow()
            {
                lock (gate)
                {
                    if (closed)
                    {
                        return false;
                    }

                    borrows++;
                    return true;
                }
            }
            internal void EndBorrow()
            {
                lock (gate)
                {
                    borrows--;
                    if (closed && borrows == 0)
                    {
                        localCpu.TrySetResult();
                    }
                }
            }
            internal object RegisterNativeConsumer()
            {
                var registration = new Registration(this);
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    nativeConsumers = checked(nativeConsumers + 1);
                    consumerRegistered = true;
                }
                return registration;
            }
            // ここで返せるのは未使用の入力だけ。
            // 処理中の利用や追跡していない利用は、返却時にそれぞれ完了を確認する。
            internal void AcknowledgeMetadataOnly()
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    metadataOnly = true;
                }
            }
            internal void RecordNativeUse(object? registration)
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (registration is null)
                    {
                        untrackedNativeUse = true;
                        return;
                    }
                    if (registration is not Registration value || !ReferenceEquals(value.Owner, this) || value.Proven)
                    {
                        throw new InvalidOperationException("Native borrow does not belong to its outstanding consumer.");
                    }
                }
            }
            internal bool ProveNativeConsumer(object registration)
            {
                lock (gate)
                {
                    if (registration is not Registration value || !ReferenceEquals(value.Owner, this))
                    {
                        throw new InvalidOperationException("Foreign native consumer proof.");
                    }

                    if (closed)
                    {
                        return false;
                    }

                    if (!value.Proven)
                    {
                        value.Proven = true;
                        nativeConsumers--;
                    }
                    return true;
                }
            }
            internal bool Release()
            {
                bool transfer;
                lock (gate)
                {
                    if (--references != 0 || unknown || releaseStarted)
                    {
                        return unknown;
                    }

                    releaseStarted = true;
                    closed = true;
                    // 同期処理の完了が確認できた出力元は、使わなかった候補を返せる。
                    // 未追跡のネイティブ評価に権限を与えたり、処理中の利用を完了扱いにしたりしない。
                    transfer = Acquired && ((!consumerRegistered && !producerCompleted && !metadataOnly) || nativeConsumers != 0 || untrackedNativeUse);
                    if (transfer)
                    {
                        unknown = true;
                        if (borrows == 0)
                        {
                            localCpu.TrySetResult();
                        }
                    }
                }
                // 通常返却では、登録したすべてのネイティブ利用を、実際のクエリで完了確認する。
                // 未追跡のコールバックや未完了の利用が残る場合は、完了不明の経路で保持する。
                if (transfer)
                {
                    RetainFailure();
                    _ = TransferAsync();
                    return true;
                }
                var errors = new List<Exception>();
                try
                {
                    Image?.Dispose();
                    Image = null;
                }
                catch (Exception error) { errors.Add(error); }
                try
                {
                    Layout?.Dispose();
                    Layout = null;
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0 && Producer is IDirectXFrameMemoryAccounting accounting)
                {
                    accounting.NativeReturnFailed();
                }

                try
                {
                    Producer?.Dispose();
                    Producer = null;
                }
                catch (Exception error) { errors.Add(error); }
                if (errors.Count != 0)
                {
                    var failure = new AggregateException("Native input release failed; ownership retained.", errors);
                    RetainFailure();
                    Cpu.TrySetException(failure);
                    Handoff.TrySetException(failure);
                    throw failure;
                }
                Cpu.TrySetResult();
                Handoff.TrySetResult();
                return false;
            }
            internal void RequestHandoff()
            {
                lock (gate)
                {
                    if (unknown || releaseStarted)
                    {
                        return;
                    }

                    unknown = true;
                    closed = true;
                    if (borrows == 0)
                    {
                        localCpu.TrySetResult();
                    }
                }
                RetainFailure();
                _ = TransferAsync();
            }
            private void RetainFailure()
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }
            }
            private async Task TransferAsync()
            {
                try
                {
                    await localCpu.Task.ConfigureAwait(false);
                    var native = new ComObject?[] { Image, Layout }.Where(value => value is { NativePointer: not 0 }).Cast<ComObject>().ToArray();
                    if (native.Length != 0)
                    {
                        NativeResourceIsolation.Retain(native);
                    }

                    Image = null;
                    Layout = null; // 移管が成立した生存中のラッパーは、ネイティブ参照専用の隔離先が所有する。
                    var upstream = Upstream ?? throw new InvalidOperationException("Missing producer handoff.");
                    var failures = new List<Exception>();
                    Task? cpuProof = null, handoffProof = null;
                    try
                    {
                        upstream.RequestHandoff();
                    }
                    catch (Exception failure) { failures.Add(failure); }
                    try
                    {
                        cpuProof = upstream.CpuClosure;
                    }
                    catch (Exception failure) { failures.Add(failure); }
                    try
                    {
                        handoffProof = upstream.HandoffCompletion;
                    }
                    catch (Exception failure) { failures.Add(failure); }
                    if (cpuProof is null || handoffProof is null)
                    {
                        failures.Add(new InvalidOperationException("Missing upstream retirement proof."));
                    }

                    if (failures.Count == 0)
                    {
                        try
                        {
                            await cpuProof!.ConfigureAwait(false);
                        }
                        catch { /* 状態の確定したタスクの原因を、後続の処理ですべて調べる。 */ }
                        if (cpuProof!.IsCompletedSuccessfully)
                        {
                            Cpu.TrySetResult();
                            try
                            {
                                await handoffProof!.ConfigureAwait(false);
                            }
                            catch { /* 元のタスクのキャンセルトークンを保持する。 */ }
                        }
                    }
                    // Request や CPU 側が失敗した場合、開始されなかった上流処理の完了を待たない。
                    // 隔離する前に、すでに確定している独立した失敗原因をすべて確認する。
                    foreach (var proof in new[] { cpuProof, handoffProof })
                    {
                        if (proof is null || !proof.IsCompleted)
                        {
                            continue;
                        }

                        if (proof.Exception is { } errors)
                        {
                            failures.AddRange(errors.Flatten().InnerExceptions);
                        }
                        else if (proof.IsCanceled)
                        {
                            try
                            {
                                proof.GetAwaiter().GetResult();
                            }
                            catch (Exception failure) { failures.Add(failure); }
                        }
                    }
                    if (failures.Count == 1)
                    {
                        throw failures[0];
                    }

                    if (failures.Count != 0)
                    {
                        throw new AggregateException("Native input upstream retirement failed.", failures);
                    }

                    Producer!.Dispose();
                    Producer = null;
                    Handoff.TrySetResult();
                    lock (retentionGate)
                    {
                        retained.Remove(this);
                    }
                }
                catch (Exception error) { Cpu.TrySetException(error); Handoff.TrySetException(error); }
            }
        }
    }
}
