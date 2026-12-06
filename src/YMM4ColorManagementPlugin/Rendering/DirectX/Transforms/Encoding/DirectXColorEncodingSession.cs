using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Encoding
{
    // このセッションは個数を制限したネイティブスロットを保持する。CPU 利用は渡された Pipeline の生成器が管理する。
    internal sealed class DirectXColorEncodingSession : IDisposable, IPreparedTransformSessionTerminal
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<DirectXColorEncodingSession> retained = [];
        private readonly object gate = new();
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly HostObjectId root, source;
        private readonly ExecutionDomain domain;
        private readonly List<DirectXColorEncodingFrameFactory> slots = new(3);
        private readonly int maximumSlots;
        private Func<int, DirectXColorEncodingFrameFactory>? createAdditionalSlot;
        private readonly List<Task> barriers = [];
        private readonly List<object> failedResources = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => completion.Task;
        Task IPreparedTransformSessionTerminal.TerminalCompletion => Completion;
        void IPreparedTransformSessionTerminal.BeginTerminal() => Dispose();
        private bool closed, executing, closing;
        internal DirectXColorEncodingSession(HostObjectId root, HostObjectId source, ExecutionDomain domain,
            Func<int, DirectXColorEncodingFrameFactory> createSlot, bool allocateOnDemand = false)
            : this(root, source, domain, createSlot, allocateOnDemand, 3) { }
        internal DirectXColorEncodingSession(HostObjectId root, HostObjectId source, ExecutionDomain domain,
            Func<int, DirectXColorEncodingFrameFactory> createSlot, bool allocateOnDemand, int maximumSlots)
        {
            ArgumentNullException.ThrowIfNull(createSlot);
            if (maximumSlots is < 3 or > 6)
            {
                throw new ArgumentOutOfRangeException(nameof(maximumSlots));
            }

            this.maximumSlots = maximumSlots;
            if (!root.IsValid || !source.IsValid || root.HostGeneration != source.HostGeneration || domain is not (ExecutionDomain.EffectPreview or ExecutionDomain.EffectExport))
            {
                throw new ArgumentException("Invalid native session identities.");
            }

            this.root = root;
            this.source = source;
            this.domain = domain;
            createAdditionalSlot = allocateOnDemand || maximumSlots > 3 ? createSlot : null;
            try
            {
                for (var index = 0; index < (allocateOnDemand ? 1 : 3); index++)
                {
                    AddSlot(createSlot);
                }
            }
            catch (Exception failure)
            {
                createAdditionalSlot = null;
                var errors = new List<Exception> { failure };
                foreach (var slot in slots.Where(slot => slot is not null).Distinct())
                {
                    try
                    {
                        slot.Dispose();
                    }
                    catch (Exception cleanup) { errors.Add(cleanup); }
                }

                if (errors.Count > 1)
                {
                    var error = new AggregateException("Native session construction cleanup failed.", errors);
                    completion.TrySetException(error);
                    lock (retentionGate)
                    {
                        retained.Add(this);
                    }

                    throw error;
                }
                throw;
            }
        }
        private DirectXColorEncodingFrameFactory AddSlot(Func<int, DirectXColorEncodingFrameFactory> create)
        {
            var next = create(slots.Count) ?? throw new InvalidOperationException("Missing native slot.");
            // 無効な新規スロットも通常の失敗処理まで保持する。
            // コールバック結果が重複した場合は、終了対象を重複排除して一度だけ返す。
            var duplicate = slots.Any(slot => ReferenceEquals(slot, next));
            slots.Add(next);
            if (duplicate || !next.IsAvailable)
            {
                throw new InvalidOperationException("Native session requires independent available slots.");
            }

            if (slots.Count == maximumSlots)
            {
                createAdditionalSlot = null;
            }

            return next;
        }
        internal CompositeFrameStatus TryExecute(IManagedEffectTransaction transaction, PreparedTransformRequest request, GpuEncodingProgram program,
            out DirectXTransformOutputLease? output)
        {
            ArgumentNullException.ThrowIfNull(transaction);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(program);
            return TryExecuteCore(transaction, request.ExecutionDomain, slot => slot.Execute(transaction, request, program), out output);
        }
        internal CompositeFrameStatus TryExecuteRgb(IManagedEffectTransaction transaction, PreparedRgbExecution request, out DirectXTransformOutputLease? output)
        {
            var requested = transaction.Frame.Domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => ExecutionDomain.Input
            };
            return TryExecuteCore(transaction, requested, slot => slot.ExecuteRgb(transaction, request), out output);
        }
        internal CompositeFrameStatus TryExecuteSharedIdentity(IManagedEffectTransaction transaction, GpuEncodingProgram program,
            out DirectXTransformOutputLease? output, bool normalizeTransparentAlpha = false)
        {
            ArgumentNullException.ThrowIfNull(transaction);
            ArgumentNullException.ThrowIfNull(program);
            var requested = transaction.Frame.Domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => ExecutionDomain.Input
            };
            return TryExecuteCore(transaction, requested, slot => slot.ExecuteSharedIdentity(transaction, program, normalizeTransparentAlpha), out output);
        }
        internal CompositeFrameStatus TryExecuteFormatIdentity(IManagedEffectTransaction transaction, GpuEncodingProgram program,
            out DirectXTransformOutputLease? output, bool normalizeTransparentAlpha = false)
        {
            var requested = transaction.Frame.Domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => ExecutionDomain.Input
            };
            return TryExecuteCore(transaction, requested, slot => slot.ExecuteFormatIdentity(transaction, program, normalizeTransparentAlpha), out output);
        }
        internal CompositeFrameStatus TryExecutePointOperation(IManagedEffectTransaction transaction, GpuEncodingProgram program,
            string operationKey, Func<Vortice.Direct2D1.ID2D1Effect> createEffect, Action<Vortice.Direct2D1.ID2D1Effect> configureEffect,
            out DirectXTransformOutputLease? output, DirectXFollowingEncodingRequest? following = null, bool sampleLocalSnapshotValidation = false)
        {
            var requested = transaction.Frame.Domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => ExecutionDomain.Input
            };
            return TryExecuteCore(transaction, requested, slot => slot.ExecutePointOperation(transaction, program, operationKey, createEffect, configureEffect, following, sampleLocalSnapshotValidation), out output);
        }
        internal CompositeFrameStatus TryExecuteInitialPointOperation(IManagedEffectTransaction transaction, GpuEncodingProgram program,
            string operationKey, Func<Vortice.Direct2D1.ID2D1Effect> createEffect, Action<Vortice.Direct2D1.ID2D1Effect> configureEffect,
            out DirectXTransformOutputLease? output, DirectXFollowingEncodingRequest? following = null)
        {
            var requested = transaction.Frame.Domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => ExecutionDomain.Input
            };
            return TryExecuteCore(transaction, requested, slot => slot.ExecuteInitialPointOperation(transaction, program, operationKey, createEffect, configureEffect, following), out output);
        }
        internal CompositeFrameStatus TryExecuteEncoding(IManagedEffectTransaction transaction, GpuEncodingProgram program,
            ColorEncodingDirection direction, out DirectXTransformOutputLease? output, bool normalizeTransparentAlpha = false, DirectXFollowingEncodingBuffers.Claim? prepared = null)
        {
            ArgumentNullException.ThrowIfNull(transaction);
            ArgumentNullException.ThrowIfNull(program);
            var requested = transaction.Frame.Domain switch
            {
                ExecutionDomain.Preview => ExecutionDomain.EffectPreview,
                ExecutionDomain.Export => ExecutionDomain.EffectExport,
                _ => ExecutionDomain.Input
            };
            return TryExecuteCore(transaction, requested, slot => slot.ExecuteEncoding(transaction, program, direction, normalizeTransparentAlpha, prepared), out output);
        }
        private CompositeFrameStatus TryExecuteCore(IManagedEffectTransaction transaction, ExecutionDomain requestedDomain,
            Func<DirectXColorEncodingFrameFactory, DirectXTransformOutputLease> execute, out DirectXTransformOutputLease? output)
        {
            output = null;
            transaction.Cancellation.ThrowIfCancellationRequested();
            DirectXColorEncodingFrameFactory? selected;
            lock (gate)
            {
                if (closed)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (Environment.CurrentManagedThreadId != thread)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (executing)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (transaction.Frame.Root != root || transaction.Frame.Source != source || requestedDomain != domain)
                {
                    return CompositeFrameStatus.WrongSource;
                }

                selected = slots.FirstOrDefault(slot => slot.IsAvailable);
                if (selected is null && (createAdditionalSlot is null || slots.Count >= maximumSlots))
                {
                    return CompositeFrameStatus.Busy;
                }

                executing = true;
            }
            DirectXFrameRetirement.Barrier? barrier = null;
            try
            {
                if (transaction.Input is not DirectXFrameInputLease input)
                {
                    throw new InvalidOperationException("Native session requires an issued input.");
                }

                if (selected is null)
                {
                    lock (gate)
                    {
                        selected = AddSlot(createAdditionalSlot!);
                    }
                }
                barrier = new(input);
                output = execute(selected);
                RegisterBarrier(barrier, output.HandoffCompletion);
                barrier = null;
                return CompositeFrameStatus.Success;
            }
            catch (Exception failure)
            {
                if (barrier is not null)
                {
                    RegisterBarrier(barrier, selected!.NativeCommitCompletion);
                    barrier = null;
                }
                lock (gate)
                {
                    closed = true;
                    executing = false;
                }
                try
                {
                    Dispose();
                }
                catch (Exception cleanup)
                {
                    if (failure is OperationCanceledException cancelled && cancelled.CancellationToken == transaction.Cancellation)
                    {
                        throw new OperationCanceledException("Native session cancelled; cleanup failed.", new AggregateException(failure, cleanup), transaction.Cancellation);
                    }

                    throw new AggregateException(failure, cleanup);
                }
                throw;
            }
            finally
            {
                lock (gate)
                {
                    executing = false;
                }
            }
        }
        private void RegisterBarrier(DirectXFrameRetirement.Barrier barrier, Task nativeCommit)
        {
            var proof = ReleaseBarrierAsync(barrier, nativeCommit);
            lock (gate)
            {
                barriers.RemoveAll(value => value.IsCompletedSuccessfully);
                barriers.Add(proof);
            }
        }
        private async Task ReleaseBarrierAsync(DirectXFrameRetirement.Barrier barrier, Task nativeCommit)
        {
            try
            {
                await nativeCommit.ConfigureAwait(false);
                barrier.Dispose();
            }
            catch
            {
                lock (gate)
                {
                    closed = true;
                    failedResources.Add(barrier);
                }
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                throw;
            }
        }
        public void Dispose() => Close(requestHandoff: true);
        internal void Drain() => Close(requestHandoff: false);
        private void Close(bool requestHandoff)
        {
            lock (gate)
            {
                if (executing)
                {
                    throw new InvalidOperationException("Native session is executing.");
                }

                if (closing)
                {
                    return;
                }

                closed = true;
                closing = true;
                createAdditionalSlot = null;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            var failures = new List<Exception>();
            foreach (var slot in slots.Distinct())
            {
                try
                {
                    if (requestHandoff)
                    {
                        slot.Dispose();
                    }
                    else
                    {
                        slot.Drain();
                    }
                }
                catch (Exception failure) { failures.Add(failure); }
            }

            _ = CompleteAsync(failures);
            if (failures.Count != 0)
            {
                throw new AggregateException("Native session close failed.", failures);
            }
        }
        private async Task CompleteAsync(List<Exception> failures)
        {
            Task[] proofs;
            lock (gate)
            {
                proofs = slots.Select(slot => slot.Completion).Concat(barriers).ToArray();
            }

            var pending = proofs.Where(proof => !proof.IsCompleted).ToList();
            while (failures.Count == 0 && !proofs.Any(proof => proof.IsFaulted || proof.IsCanceled) && pending.Count != 0)
            {
                await Task.WhenAny(pending).ConfigureAwait(false);
                pending.RemoveAll(proof => proof.IsCompleted);
            }
            foreach (var proof in proofs)
            {
                if (proof.IsFaulted)
                {
                    failures.AddRange(proof.Exception!.Flatten().InnerExceptions);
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

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Native session retirement failed.", failures));
                return;
            }
            completion.TrySetResult();
            lock (retentionGate)
            {
                retained.Remove(this);
            }
        }
    }
}
