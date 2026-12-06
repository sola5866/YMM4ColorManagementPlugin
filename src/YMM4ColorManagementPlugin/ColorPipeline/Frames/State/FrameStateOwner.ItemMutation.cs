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

                var guard = new FramePublicationMutationGuard(this, read.Source, read.Token);
                holder.MutationGuards.Add(guard);
                return guard;
            }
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
