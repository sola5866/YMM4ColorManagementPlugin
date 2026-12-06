using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement
{
    internal sealed class DirectXFrameDrawRetirementFactory(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context) : IFrameDrawRetirementFactory
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        public IFrameDrawRetirement Create(FrameDrawBatch borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            if (Environment.CurrentManagedThreadId != thread || borrowed.Context != identity.Stamp || !identity.IsCurrent(context)
                || !borrowed.ReadAuthority.IsCurrent)
            {
                throw new InvalidOperationException("Draw acquisition requires its issued current native root and thread.");
            }

            borrowed.RevalidateBorrowedFacts();
            var record = new DirectXFrameRetirement(borrowed.Frame, borrowed.Context, context, borrowed.ReadAuthority);
            try
            {
                record.Root = (DirectXRootDrawRetirement)new DirectXRootDrawRetirementFactory(identity, context)
                    .Create(FrameDrawBatch.Capture(borrowed.Frame, borrowed.Context, borrowed.Root, [], borrowed.ReadAuthority, borrowed.SelectedItem));
                record.RootBarrier = new(record.Root.NativeHold.Input);
                foreach (var value in borrowed.Outputs)
                {
                    record.Add(value.Output, value.Info, value.Ticket, null, identity);
                }

                borrowed.RevalidateBorrowedFacts();
                record.ValidateAcquired();
                return record;
            }
            catch (Exception failure) { record.CloseFailedAcquisition(failure); throw; }
        }
    }

    internal sealed class DirectXFrameUpdateRetirementFactory(DirectXFrameIdentityOwner identity, ID2D1DeviceContext context) : IFrameUpdateRetirementFactory
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        public IFrameUpdateRetirement Create(FrameUpdateBatch borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            if (Environment.CurrentManagedThreadId != thread || borrowed.Context != identity.Stamp || !identity.IsCurrent(context))
            {
                throw new InvalidOperationException("Update acquisition requires its issued native context and thread.");
            }

            var record = new DirectXFrameRetirement(borrowed.Frame, borrowed.Context, context, null);
            try
            {
                foreach (var value in borrowed.Outputs)
                {
                    record.Add(value.Output, value.Info, null, value.Hold, identity);
                }

                foreach (var value in borrowed.Outputs)
                {
                    if (!FrameBorrow.Matches(value.Info, value.Output.Info) || !ReferenceEquals(value.Output.Use, value.Owner) || !value.Owner.IsUpdateHoldOpen(value.Hold))
                    {
                        throw new InvalidOperationException("Update ownership changed during native acquisition.");
                    }
                }

                record.ValidateAcquired();
                return record;
            }
            catch (Exception failure) { record.CloseFailedAcquisition(failure); throw; }
        }
    }

    /// <summary>ここで保持するのは Rendering が所有する参照です。CPU 側の読取り許可と供給側の現行性はパイプラインが管理します。
    /// 実際の各消費側のマーカーには固定の進行位置があり、完了不明の場合は取得したすべてのオブジェクトを保持します。</summary>
    internal sealed class DirectXFrameRetirement(FrameStamp frame, ExecutionContextStamp context, ID2D1DeviceContext borrowedContext, IFrameDrawReadAuthority? readAuthority)
        : IFrameDrawRetirement, IFrameUpdateRetirement
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<DirectXFrameRetirement> retained = [];
        private readonly object gate = new();
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly List<OutputHold> outputs = [];
        private readonly List<IDisposable> previewResources = [];
        // 完了不明で参照を保持する場合も、ルートと同じ描画の進行位置を使う。
        internal void RetainPreviewResources(IDisposable resources)
        {
            lock (gate)
            {
                if (Environment.CurrentManagedThreadId != thread || graphClosed || unknown || disposed)
                {
                    throw new InvalidOperationException("Preview retirement is closed.");
                }

                previewResources.Add(resources);
            }
        }
        private readonly TaskCompletionSource cpu = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource handoff = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool graphClosed, unknown, disposed, proven;
        private int calls;
        public FrameStamp Frame { get; } = frame;
        public ExecutionContextStamp Context { get; } = context;
        public Task CpuClosure => cpu.Task;
        public Task HandoffCompletion => handoff.Task;
        internal DirectXRootDrawRetirement? Root;
        internal Barrier? RootBarrier;
        internal sealed class Barrier : IDisposable
        {
            private DirectXFrameInputLease? input;
            internal Barrier(DirectXFrameInputLease borrowed)
            {
                input = (DirectXFrameInputLease)borrowed.Retain();
                try
                {
                    input.BeginConsumerCall();
                }
                catch { input.Dispose(); input = null; throw; }
            }
            public void Dispose()
            {
                var held = Interlocked.Exchange(ref input, null);
                if (held is null)
                {
                    return;
                }

                try
                {
                    held.EndConsumerCall();
                }
                finally { held.Dispose(); }
            }
        }
        private sealed record OutputHold(DirectXTransformOutputLease Output, ColorFrameInfo Info,
            DirectXTransformOutputLease.Consumer Consumer, IFrameReadTicket? Read, IFrameUpdateHold? Update);
        internal void Add(ITransformOutputLease borrowed, ColorFrameInfo header, IFrameReadTicket? read, IFrameUpdateHold? update, DirectXFrameIdentityOwner identity)
        {
            if (borrowed is not DirectXTransformOutputLease native || !native.IsIssuedBy(identity, borrowedContext))
            {
                throw new InvalidOperationException("Retirement requires its issued native output.");
            }

            DirectXTransformOutputLease? owned = null;
            DirectXCompletionMarker? marker = null;
            DirectXTransformOutputLease.Consumer? consumer = null;
            try
            {
                owned = (DirectXTransformOutputLease)native.Retain();
                marker = DirectXCompletionMarker.Acquire(identity, borrowedContext, reuseResources: true);
                consumer = owned.RegisterConsumer(marker);
                marker = null;
                outputs.Add(new(owned, header, consumer, read, update));
                owned = null;
                consumer = null;
            }
            catch (Exception failure)
            {
                var errors = new List<Exception> { failure };
                try
                {
                    consumer?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    owned?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                try
                {
                    marker?.Dispose();
                }
                catch (Exception cleanup) { errors.Add(cleanup); }
                if (errors.Count > 1)
                {
                    throw new AggregateException("Native output retirement acquisition failed.", errors);
                }

                throw;
            }
        }
        internal void ValidateAcquired()
        {
            foreach (var value in outputs)
            {
                if (!FrameBorrow.Matches(value.Info, value.Output.Info) || value.Output.Use is not IFrameUseOwner owner
                    || (value.Read is not null ? !owner.IsReadTicketOpen(value.Read) : value.Update is null || !owner.IsUpdateHoldOpen(value.Update)))
                {
                    throw new InvalidOperationException("Acquired native output ownership no longer matches its exact CPU ticket.");
                }
            }
        }
        internal bool MatchesRoot(IColorFrame input, ID2D1DeviceContext context) => context.NativePointer != 0 && context.NativePointer == borrowedContext.NativePointer &&
            Root is not null && readAuthority is not null && Root.NativeHold.Matches(input, readAuthority);
        internal void BorrowRoot(Action<ID2D1Image, ID2D1Image> callback)
        {
            Enter();
            try
            {
                if (Root is null)
                {
                    throw new InvalidOperationException("Update retirement has no root Draw borrow.");
                }

                Root.NativeHold.Borrow(borrowedContext, callback);
            }
            finally { Leave(); }
        }
        internal void BorrowOutput(int index, Action<ID2D1Image, ID2D1Image> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            Enter();
            try
            {
                if (readAuthority is not null && !readAuthority.IsCurrent)
                {
                    throw new InvalidOperationException("Draw source read ended.");
                }

                var value = outputs[index];
                if (value.Read is not null)
                {
                    value.Output.Borrow(borrowedContext, value.Read, value.Consumer, callback);
                }
                else
                {
                    value.Output.Borrow(borrowedContext, value.Update!, value.Consumer, callback);
                }

                if (readAuthority is not null && !readAuthority.IsCurrent)
                {
                    throw new InvalidOperationException("Draw source read closed during output evaluation.");
                }
            }
            finally { Leave(); }
        }
        private void Enter()
        {
            lock (gate)
            {
                if (Environment.CurrentManagedThreadId != thread || graphClosed || unknown || disposed)
                {
                    throw new InvalidOperationException("Native retirement evaluation is closed or on a foreign thread.");
                }

                calls++;
            }
        }
        private void Leave()
        {
            lock (gate)
            {
                calls--;
            }
        }
        public CompositeFrameStatus EnqueueCompletionMarker(ExecutionContextStamp exactContext) => Query(exactContext, false);
        public CompositeFrameStatus ReportCompleted(ExecutionContextStamp exactContext) => Query(exactContext, true);
        public CompositeFrameStatus PollCompletion(ExecutionContextStamp exactContext) => Query(exactContext, true);
        private CompositeFrameStatus Query(ExecutionContextStamp exact, bool poll)
        {
            lock (gate)
            {
                if (unknown || disposed)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (Environment.CurrentManagedThreadId != thread)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (exact != Context)
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                if (calls != 0)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (!poll)
                {
                    graphClosed = true;
                }

                calls++;
            }
            try
            {
                var failure = CompositeFrameStatus.Success;
                var busy = false;
                void Observe(CompositeFrameStatus status)
                {
                    if (status == CompositeFrameStatus.Busy)
                    {
                        busy = true;
                    }
                    else if (status != CompositeFrameStatus.Success && failure == CompositeFrameStatus.Success)
                    {
                        failure = status;
                    }
                }
                // 途中で失敗しても、すべての処理口を元の順序で確認する。
                // 確認のたびにリストを割り当てず、最初の失敗と待機中かどうかだけを保持する。
                if (Root is not null)
                {
                    Observe(poll ? Root.ReportCompleted(exact) : Root.EnqueueCompletionMarker(exact));
                }

                foreach (var value in outputs)
                {
                    Observe(poll ? value.Consumer.Poll(exact) : value.Consumer.Enqueue(exact));
                }

                if (failure != CompositeFrameStatus.Success)
                {
                    RequestHandoff();
                    return failure;
                }
                if (busy)
                {
                    return CompositeFrameStatus.Busy;
                }

                lock (gate)
                {
                    if (unknown)
                    {
                        return CompositeFrameStatus.ProviderStopped;
                    }

                    if (poll)
                    {
                        proven = true;
                    }
                }
                return CompositeFrameStatus.Success;
            }
            catch { RequestHandoff(); throw; }
            finally { Leave(); }
        }
        public void ReportCompletionUnknown(CompositeFrameStatus reason) => RequestHandoff();
        public void RequestHandoff()
        {
            lock (gate)
            {
                if (unknown || disposed)
                {
                    return;
                }

                unknown = true;
                graphClosed = true;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            var failures = new List<Exception>();
            try
            {
                Root?.RequestHandoff();
            }
            catch (Exception failure) { failures.Add(failure); }
            foreach (var value in outputs)
            {
                try
                {
                    value.Output.RequestHandoff();
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count != 0)
            {
                Fail(new AggregateException("Native retirement closure failed.", failures));
                return;
            }
            _ = HandoffAsync();
        }
        private async Task HandoffAsync()
        {
            try
            {
                var native = outputs.SelectMany(value => new[] { value.Output.CpuClosure, value.Output.HandoffCompletion }).ToList();
                if (Root is not null)
                {
                    native.Add(Root.CpuClosure);
                }

                await AwaitProofs(native).ConfigureAwait(false);
                cpu.TrySetResult();
                RootBarrier?.Dispose();
                var upstream = outputs.Select(value => value.Output.CleanupCompletion).ToList();
                if (Root is not null)
                {
                    upstream.Add(Root.HandoffCompletion);
                }

                await AwaitProofs(upstream).ConfigureAwait(false);
                var release = ReleaseOwned();
                await AwaitProofs(release.Cpu).ConfigureAwait(false);
                await AwaitProofs(release.Handoff).ConfigureAwait(false);
                handoff.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            catch (Exception failure) { Fail(failure); }
        }
        internal void CloseFailedAcquisition(Exception original)
        {
            try
            {
                RequestHandoff();
            }
            catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
        }
        private sealed record OwnedRelease(Task[] Cpu, Task[] Handoff);
        private OwnedRelease ReleaseOwned()
        {
            var failures = new List<Exception>();
            var proofs = new List<Task>();
            var cpuProofs = new List<Task>();
            foreach (var value in outputs)
            {
                try
                {
                    value.Consumer.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
                try
                {
                    if (value.Output.DisposeAndRequiresHandoff())
                    {
                        cpuProofs.Add(value.Output.CpuClosure);
                        proofs.Add(value.Output.CleanupCompletion);
                    }
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            foreach (var resource in previewResources.AsEnumerable().Reverse())
            {
                try
                {
                    // 所有権の引き渡しが成功した場合も、描画の完了は別に確認する。
                    if (!proven && resource is IDirectXFrameMemoryAccounting memory)
                    {
                        memory.NativeReturnFailed();
                    }

                    resource.Dispose();
                }
                catch (Exception failure) { failures.Add(failure); }
            }

            try
            {
                RootBarrier?.Dispose();
            }
            catch (Exception failure) { failures.Add(failure); }
            try
            {
                Root?.Dispose();
            }
            catch (Exception failure) { failures.Add(failure); }
            if (Root is not null)
            {
                cpuProofs.Add(Root.CpuClosure);
                proofs.Add(Root.HandoffCompletion);
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Native retirement reference cleanup failed.", failures);
            }

            previewResources.Clear();
            return new(cpuProofs.ToArray(), proofs.ToArray());
        }
        private static async Task AwaitProofs(IEnumerable<Task> tasks)
        {
            var proofs = tasks.ToArray();
            try
            {
                await Task.WhenAll(proofs).ConfigureAwait(false);
            }
            catch { /* 元のタスクの失敗原因は下の処理でまとめて確認する。 */ }
            var failures = new List<Exception>();
            foreach (var proof in proofs)
            {
                try
                {
                    proof.GetAwaiter().GetResult();
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count != 0)
            {
                throw new AggregateException("Native retirement proofs failed.", failures);
            }
        }
        private async Task CompleteOrdinaryAsync(OwnedRelease release)
        {
            try
            {
                await AwaitProofs(release.Cpu).ConfigureAwait(false);
                cpu.TrySetResult();
                await AwaitProofs(release.Handoff).ConfigureAwait(false);
                handoff.TrySetResult();
                lock (retentionGate)
                {
                    retained.Remove(this);
                }
            }
            catch (Exception failure) { Fail(failure); }
        }
        private void Fail(Exception failure)
        {
            lock (retentionGate)
            {
                retained.Add(this);
            }

            cpu.TrySetException(failure);
            handoff.TrySetException(failure);
        }
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed || unknown)
                {
                    return;
                }

                if (proven && calls == 0)
                {
                    disposed = true;
                }
            }
            if (!disposed)
            {
                RequestHandoff();
                return;
            }
            try
            {
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                _ = CompleteOrdinaryAsync(ReleaseOwned());
            }
            catch (Exception failure) { Fail(failure); throw; }
        }
    }
}
