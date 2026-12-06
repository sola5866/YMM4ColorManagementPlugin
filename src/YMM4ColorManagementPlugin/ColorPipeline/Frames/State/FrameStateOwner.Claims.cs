using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        private static PendingFrameUpdateBatch[] AllPending(Holder holder)
            => holder.Pending.Concat(holder.Claims.SelectMany(value => value.Batches)).Distinct().ToArray();
        internal bool TryClaim(FrameSourceHandle source, FrameStamp frame, ExecutionContextStamp context, out FrameUpdateClaim? claim, bool allowUnavailable = false)
        {
            claim = null;
            if (!TryBeginRead(source, frame, context, out var read, allowUnavailable))
            {
                return false;
            }

            var transferred = false;
            try
            {
                lock (gate)
                {
                    if (!sources.TryGetValue(source.Source, out var holder) || !ReferenceEquals(holder.Handle, source)
                        || !CanCommitRead(holder, read!))
                    {
                        return false;
                    }

                    holder.Pending.RemoveAll(value => value.Completion.IsCompletedSuccessfully);
                    var selected = new FrameUpdateClaim(this, read!, holder.Pending.ToArray());
                    holder.Claims.Add(selected);
                    holder.Pending.Clear();
                    claim = selected;
                    transferred = true;
                    _ = ObserveClaimAsync(holder, selected);
                }
                return true;
            }
            finally
            {
                if (!transferred)
                {
                    read!.Dispose();
                }
            }
        }
        internal bool CanStartClaim(FrameUpdateClaim claim)
        {
            lock (gate)
            {
                return sources.TryGetValue(claim.Source.Source, out var holder) && ReferenceEquals(holder.Handle, claim.Source)
                    && holder.Claims.Contains(claim) && CanCommitRead(holder, claim.Read);
            }
        }
        internal bool IsExactClaim(FrameUpdateClaim claim)
        {
            lock (gate)
            {
                return sources.TryGetValue(claim.Source.Source, out var holder) && ReferenceEquals(holder.Handle, claim.Source)
                    && holder.Claims.Contains(claim);
            }
        }
        internal bool TryReturnClaim(FrameUpdateClaim claim)
        {
            lock (gate)
            {
                if (!sources.TryGetValue(claim.Source.Source, out var holder) || !ReferenceEquals(holder.Handle, claim.Source)
                    || !holder.Claims.Contains(claim) || claim.DrawAttachment is not null || !CanCommitRead(holder, claim.Read))
                {
                    return false;
                }
                // CPU 読取り中は Update とソースの差し替えを防ぐ。この返却処理はプロバイダーを呼び出さない。
                // 取得時に確定した参照の所有権を一度だけ移す。
                holder.Pending.AddRange(claim.Batches.Where(value => !value.Completion.IsCompletedSuccessfully));
                holder.Claims.Remove(claim);
                return true;
            }
        }
        private async Task ObserveClaimAsync(Holder holder, FrameUpdateClaim claim)
        {
            try
            {
                await claim.Completion.ConfigureAwait(false);
                lock (gate)
                {
                    if (IsRegistered(holder))
                    {
                        holder.Claims.Remove(claim);
                    }
                }
            }
            catch (Exception failure)
            {
                lock (gate)
                {
                    if (!IsRegistered(holder))
                    {
                        return;
                    }

                    holder.Failures.Add(failure);
                    MarkClosing(holder, "claim-ownership-failed");
                }
            }
            StartClosing(holder);
        }
    }
}
