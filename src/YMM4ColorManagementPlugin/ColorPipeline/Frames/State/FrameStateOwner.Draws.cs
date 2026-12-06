using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.Use;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        internal CompositeFrameStatus BeginClaimNativeOperation(FrameUpdateClaim claim, bool requireRead)
        {
            lock (gate)
            {
                if (!sources.TryGetValue(claim.Source.Source, out var holder) || !ReferenceEquals(holder.Handle, claim.Source)
                    || !holder.Claims.Contains(claim))
                {
                    return CompositeFrameStatus.SourceDisposed;
                }

                CloseOnPendingFailure(holder);
                if (disposed || holder.Closing)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (holder.InFlight != 0)
                {
                    return CompositeFrameStatus.Busy;
                }

                if (requireRead && !CanCommitRead(holder, claim.Read))
                {
                    return CompositeFrameStatus.StaleFrame;
                }

                holder.InFlight++;
                return CompositeFrameStatus.Success;
            }
        }
        internal bool CanFinishClaimNativeOperation(FrameUpdateClaim claim)
        {
            lock (gate)
            {
                if (!sources.TryGetValue(claim.Source.Source, out var holder) || !ReferenceEquals(holder.Handle, claim.Source)
                    || !holder.Claims.Contains(claim))
                {
                    return false;
                }

                CloseOnPendingFailure(holder);
                return !disposed && !holder.Closing;
            }
        }
        internal void EndClaimNativeOperation(FrameUpdateClaim claim)
        {
            Holder? holder;
            lock (gate)
            {
                sources.TryGetValue(claim.Source.Source, out holder);
            }

            if (holder is not null && ReferenceEquals(holder.Handle, claim.Source))
            {
                EndOperation(holder);
            }
        }
        internal void FaultClaimNativeOperation(FrameUpdateClaim claim, Exception failure)
        {
            lock (gate)
            {
                if (sources.TryGetValue(claim.Source.Source, out var holder) && ReferenceEquals(holder.Handle, claim.Source))
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "draw-native-operation-failed");
                }
            }
        }
        internal void AttachDraw(FrameUpdateClaim claim, IColorFrame borrowedRoot, FrameDrawAttachment record, bool selectedItem)
        {
            ArgumentNullException.ThrowIfNull(borrowedRoot);
            Holder holder;
            lock (gate)
            {
                if (!sources.TryGetValue(claim.Source.Source, out holder!) || !ReferenceEquals(holder.Handle, claim.Source)
                    || !holder.Claims.Contains(claim) || !CanCommitRead(holder, claim.Read) || holder.InFlight != 0 || drawFactory is null)
                {
                    throw new InvalidOperationException("Draw factory requires the exact open source reader.");
                }

                if (selectedItem && (!holder.NativePreviewComposite || holder.CompositeInfo?.Info.Stage != FrameStage.ProcessedRgb))
                {
                    throw new InvalidOperationException("Selected item draw requires its private publication.");
                }

                record.Start();
                holder.DrawCreating = claim;
                holder.InFlight++;
            }
            try
            {
                var before = claim.Read.Set.CaptureDraw(borrowedRoot, claim.Tickets, claim.Read, selectedItem);
                var endpoint = drawFactory.Create(before) ?? throw new InvalidOperationException("Draw factory returned no endpoint.");
                record.Own(endpoint); // メタデータの取得に失敗したり、呼び出し元が閉じたりする前に、取得した資源を所有する。
                if (endpoint.Frame != before.Frame || endpoint.Context != before.Context)
                {
                    throw new InvalidOperationException("Draw endpoint differs from its fixed consumer frame.");
                }

                before.RevalidateBorrowedFacts();
                record.Validate(); // 同じ取得結果を所有済みなら、直後に受け付けが閉じても引き渡せる。
                lock (gate)
                {
                    if (!holder.Claims.Contains(claim) || !ReferenceEquals(holder.DrawCreating, claim) || !CanCommitRead(holder, claim.Read))
                    {
                        throw new InvalidOperationException("Draw reader closed during factory creation.");
                    }
                }
            }
            catch (Exception failure)
            {
                record.Fail(failure);
                lock (gate)
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "draw-factory-failed");
                }
                throw;
            }
            finally
            {
                lock (gate)
                {
                    holder.DrawCreating = null;
                }

                EndOperation(holder);
            }
        }
    }
}
