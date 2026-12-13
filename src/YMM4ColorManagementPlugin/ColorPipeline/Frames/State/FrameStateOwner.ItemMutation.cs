namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        // 変更を保護するガードは、読み取りや GPU 処理の権限を発行しない。
        // 呼び出し元は、このグラフの評価と GPU 側の利用者の権限がすべて終了するまでガードを保持する。
        internal FramePublicationMutationGuard PinCompletedItemGraph(FrameSourceRead read)
        {
            lock (gate)
            {
                var holder = Require(read.Source);
                if (!ReferenceEquals(read.Owner, this) || !CanCommitRead(holder, read)
                    || !IsItemPublicationCompleted(read.Source, read.Token))
                {
                    throw new InvalidOperationException("Mutation guard requires the exact normally completed item publication read.");
                }

                return AddItemGraphGuard(holder, read.Token);
            }
        }
        internal FramePublicationMutationGuard PinCompletedItemGraphForJoin(FrameItemUpdateBatch batch, FrameSourceHandle source, FrameExecutionToken token)
        {
            lock (gate)
            {
                var holder = Require(source);
                if (!CanImportCompletedItem(batch, holder, token))
                {
                    throw new InvalidOperationException("Mutation guard requires a completed item of the joined parent Update.");
                }

                return AddItemGraphGuard(holder, token);
            }
        }
        private bool CanImportCompletedItem(FrameItemUpdateBatch batch, Holder holder, FrameExecutionToken token)
        {
            if (!ReferenceEquals(batch.Owner, this))
            {
                return false;
            }

            CloseOnPendingFailure(holder);
            var parent = batch.ParentToken.Frame;
            var item = token.Frame;
            return batch.Thread == Environment.CurrentManagedThreadId && batch.Active == 0 && batch.IsCurrent
                && parent.Root == item.Root && parent.Domain == item.Domain && parent.Position == item.Position
                && parent.UpdateSequence == item.UpdateSequence
                && batch.Claimed.TryGetValue(holder.Handle.Source, out var claimed) && ReferenceEquals(claimed, token)
                && IsItemPublicationCompleted(holder.Handle, token);
        }
        private FramePublicationMutationGuard AddItemGraphGuard(Holder holder, FrameExecutionToken token)
        {
            var guard = new FramePublicationMutationGuard(this, holder.Handle, token);
            holder.MutationGuards.Add(guard);
            return guard;
        }
        internal void ReturnItemGraphGuard(FramePublicationMutationGuard guard)
        {
            Holder? holder;
            lock (gate)
            {
                if (!ReferenceEquals(guard.Owner, this) || !sources.TryGetValue(guard.Source.Source, out holder)
                    || !ReferenceEquals(holder.Handle, guard.Source) || !holder.MutationGuards.Remove(guard))
                {
                    return;
                }
            }
            StartClosing(holder);
        }
    }

    internal sealed class FramePublicationMutationGuard(FrameStateOwner owner, FrameSourceHandle source, FrameExecutionToken token) : IDisposable
    {
        internal FrameStateOwner Owner => owner;
        internal FrameSourceHandle Source => source;
        internal FrameExecutionToken Token => token;
        private int returned;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref returned, 1) == 0)
            {
                owner.ReturnItemGraphGuard(this);
            }
        }
    }
}
