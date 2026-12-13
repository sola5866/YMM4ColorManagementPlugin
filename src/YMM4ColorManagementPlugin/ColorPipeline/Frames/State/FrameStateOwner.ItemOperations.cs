using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        internal FrameItemUpdateBatch BeginItemBatch(FrameSourceHandle parent, FrameExecutionToken token)
        {
            lock (gate)
            {
                var holder = RequireRoot(parent, token);
                var batch = new FrameItemUpdateBatch(this, parent, token);
                holder.ItemBatches.Add(batch);
                return batch;
            }
        }
        internal string? GetItemBatchRejection(FrameItemUpdateBatch batch)
        {
            lock (gate)
            {
                if (disposed || !ReferenceEquals(batch.Owner, this))
                {
                    return "parent-owner-unavailable";
                }

                if (batch.Closed)
                {
                    return "parent-batch-closed";
                }

                if (!sources.TryGetValue(batch.Parent.Source, out var holder) || !ReferenceEquals(holder.Handle, batch.Parent))
                {
                    return "parent-source-replaced";
                }

                CloseOnPendingFailure(holder);
                if (holder.Closing)
                {
                    return "parent-source-closing";
                }

                if (!holder.Updating)
                {
                    return "parent-update-ended";
                }

                if (!holder.ItemBatches.Contains(batch))
                {
                    return "parent-batch-unregistered";
                }

                if (!ReferenceEquals(holder.Active, batch.ParentToken))
                {
                    return "parent-token-replaced";
                }

                if (batch.ParentToken.IsFaulted)
                {
                    return "parent-token-faulted";
                }

                if (batch.ParentToken.RetirementSucceeded is not null)
                {
                    return "parent-retirement-published";
                }

                return null;
            }
        }
        // 受付中の親 Update に属するアイテムごとに、コールバックの許可を一度だけ消費する。
        internal FrameItemUpdateOperation BeginItemOperation(FrameItemUpdateBatch batch, FrameSourceHandle source, ExecutionContextStamp context, int? layer)
        {
            lock (gate)
            {
                if (!batch.IsCurrent || source.Root != batch.Parent.Root || ReferenceEquals(source, batch.Parent))
                {
                    throw new InvalidOperationException("Item callback has no exact parent permit.");
                }

                Require(source);
                if (!batch.Claimed.TryAdd(source.Source, null))
                {
                    throw new InvalidOperationException("Item callback parent permit was already consumed.");
                }

                batch.Active++;
            }
            FrameExecutionToken? token = null;
            try
            {
                token = BeginUpdate(source, batch.ParentToken.Usage, batch.ParentToken.Frame.UpdateSequence, batch.ParentToken.Frame.Position, context)
                    ?? throw new InvalidOperationException("Managed item callback has no frame token.");
                lock (gate)
                {
                    if (!batch.IsCurrent)
                    {
                        throw new InvalidOperationException("Parent admission changed while opening item callback.");
                    }

                    // 合流側は、同じ項目の別のバッチで発行した更新を取り込めない。
                    batch.Claimed[source.Source] = token;
                }

                return new(this, batch, source, token);
            }
            catch (Exception primary)
            {
                batch.RecordFirstFailure(primary, layer);
                batch.ParentToken.Fault("item-admission-failed");
                token?.Fault("item-admission-failed");
                try
                {
                    if (token is not null)
                    {
                        EndUpdate(source, token);
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                finally
                {
                    lock (gate)
                    {
                        batch.Active--;
                    }
                }
                throw;
            }
        }
        internal void EndItemOperation(FrameItemUpdateOperation operation)
        {
            lock (gate)
            {
                if (!sources.TryGetValue(operation.Source.Source, out var holder) || !ReferenceEquals(holder.Handle, operation.Source))
                {
                    throw new InvalidOperationException("Item callback source registration changed before return.");
                }

                if (operation.Token.IsFaulted || operation.Token.RetirementSucceeded is not true
                    || !ReferenceEquals(holder.CompletedItemPublication, operation.Token))
                {
                    operation.Token.Fault("item-callback-incomplete");
                    operation.Batch.ParentToken.Fault("item-callback-failed");
                }
            }
            EndUpdate(operation.Source, operation.Token);
            lock (gate)
            {
                operation.Batch.Active--;
            }
        }
        // 許可を発行したスレッドで全コールバックを合流させてから、親の保持元に終了処理を進めさせる。
        internal void EndItemBatch(FrameItemUpdateBatch batch)
        {
            Holder holder;
            lock (gate)
            {
                if (batch.Closed)
                {
                    return;
                }

                if (batch.Thread != Environment.CurrentManagedThreadId || batch.Active != 0)
                {
                    throw new InvalidOperationException("Item batch must join its callbacks on the admitting thread before return.");
                }

                if (!sources.TryGetValue(batch.Parent.Source, out holder!) || !ReferenceEquals(holder.Handle, batch.Parent)
                    || !holder.ItemBatches.Remove(batch))
                {
                    throw new InvalidOperationException("Item batch parent registration changed.");
                }

                batch.Closed = true;
            }
            StartClosing(holder);
        }
    }

    internal sealed class FrameItemUpdateBatch(FrameStateOwner owner, FrameSourceHandle parent, FrameExecutionToken token) : IDisposable
    {
        internal sealed record Failure(Exception Error, int? Layer, int Thread);
        internal FrameStateOwner Owner => owner;
        internal FrameSourceHandle Parent => parent;
        internal FrameExecutionToken ParentToken => token;
        internal int Thread { get; } = Environment.CurrentManagedThreadId;
        internal readonly Dictionary<HostObjectId, FrameExecutionToken?> Claimed = [];
        internal int Active;
        internal bool Closed;
        private Failure? firstFailure;
        private int failureLogged, rejectionRecorded;
        internal string? Rejection => owner.GetItemBatchRejection(this);
        internal bool IsCurrent => Rejection is null;
        internal bool RecordFirstRejection() => Interlocked.CompareExchange(ref rejectionRecorded, 1, 0) == 0;
        internal void RecordFirstFailure(Exception error, int? layer)
        {
            if (Volatile.Read(ref firstFailure) is null)
            {
                Interlocked.CompareExchange(ref firstFailure, new(error, layer, Environment.CurrentManagedThreadId), null);
            }
        }
        internal Failure? TakeFirstFailureForLog()
        {
            var failure = Volatile.Read(ref firstFailure);
            return failure is not null && Interlocked.CompareExchange(ref failureLogged, 1, 0) == 0 ? failure : null;
        }
        internal FrameItemUpdateOperation Begin(FrameSourceHandle source, ExecutionContextStamp context, int? layer = null)
            => owner.BeginItemOperation(this, source, context, layer);
        public void Dispose() => owner.EndItemBatch(this);
    }

    internal sealed class FrameItemUpdateOperation(FrameStateOwner owner, FrameItemUpdateBatch batch, FrameSourceHandle source, FrameExecutionToken token) : IDisposable
    {
        internal FrameItemUpdateBatch Batch => batch;
        internal FrameSourceHandle Source => source;
        internal FrameExecutionToken Token => token;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private bool closed;
        internal void RequireCurrent()
        {
            var reason = closed ? "item-callback-closed" : thread != Environment.CurrentManagedThreadId ? "item-callback-thread"
                : batch.Rejection ?? owner.GetUpdateRejection(source, token);
            if (reason is not null)
            {
                throw new InvalidOperationException($"Item callback token/thread or exact parent permit changed. Reason={reason}; ParentFault={batch.ParentToken.FaultReason ?? "none"}; ItemFault={token.FaultReason ?? "none"}.");
            }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("Item callback must return on its issuing thread.");
            }

            if (token.RetirementSucceeded is not true)
            {
                token.Fault("item-callback-incomplete");
            }

            owner.EndItemOperation(this);
            closed = true;
        }
    }
}
