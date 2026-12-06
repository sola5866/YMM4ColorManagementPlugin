using System.Diagnostics;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        // 他スレッドがグラフを取り込む前に、発行したワーカー自身がその端点で GPU の使用終了を確認する。
        // Update の成功だけでは GPU 処理の完了を確認できない。
        internal void CompleteItemPublication(FrameSourceHandle source, FrameExecutionToken token)
        {
            Holder holder;
            FrameSetUpdatePublication publication;
            PendingFrameUpdateBatch[] batches;
            lock (gate)
            {
                holder = Require(source);
                if (!holder.Updating || holder.Thread != Environment.CurrentManagedThreadId || holder.InFlight != 0
                    || !ReferenceEquals(holder.Active, token) || !ReferenceEquals(holder.SetToken, token)
                    || holder.CurrentSet is not { IsPublished: true } set || holder.Publication is not { } published
                    || !published.IsFor(set) || token.IsFaulted || token.RetirementSucceeded is not true)
                {
                    throw new InvalidOperationException("Item completion requires its exact published Update on the issuing thread.");
                }

                publication = published;
                batches = AllPending(holder).Where(batch => batch.Frame == token.Frame && batch.Context == token.Context).ToArray();
                holder.InFlight++;
            }
            bool Current()
            {
                lock (gate)
                {
                    return !disposed && IsRegistered(holder) && !holder.Closing && holder.Updating
                    && holder.Thread == Environment.CurrentManagedThreadId && holder.InFlight == 1
                    && ReferenceEquals(holder.Active, token) && ReferenceEquals(holder.SetToken, token)
                    && ReferenceEquals(holder.Publication, publication) && !token.IsFaulted;
                }
            }
            try
            {
                var timer = Stopwatch.StartNew();
                var spin = new SpinWait();
                var playing = token.Usage == "Playing";
                foreach (var batch in batches)
                {
                    if (!Current())
                    {
                        throw new InvalidOperationException("Item publication changed before retirement.");
                    }

                    var status = batch.EnqueueCompletionMarker(token.Context);
                    if (status != CompositeFrameStatus.Success)
                    {
                        throw new InvalidOperationException("Item publication enqueue failed: " + status);
                    }

                    while ((status = batch.PollCompletion(token.Context)) == CompositeFrameStatus.Busy)
                    {
                        if (!Current())
                        {
                            throw new InvalidOperationException("Item publication changed during retirement.");
                        }

                        if (timer.Elapsed >= CloseDrainTimeoutForTests)
                        {
                            throw new TimeoutException("Item publication GPU retirement.");
                        }
                        // 親は次のフレームを記録する前にこのワーカーの終了を待つ。
                        // 再生中はスレッドを譲りながら待ち、正の時間を指定してスリープする処理は避ける。
                        if (playing)
                        {
                            spin.SpinOnce(sleep1Threshold: -1);
                        }
                        else
                        {
                            spin.SpinOnce();
                        }
                    }
                    if (status != CompositeFrameStatus.Success || !batch.IsNormallyCompleted)
                    {
                        throw new InvalidOperationException("Item publication did not complete normally: " + status);
                    }
                }
                lock (gate)
                {
                    if (!Current() || !publication.IsEmpty && !publication.IsNormallyCompleted)
                    {
                        throw new InvalidOperationException("Item publication completion proof changed.");
                    }

                    holder.CompletedItemPublication = token;
                }
            }
            catch (Exception failure)
            {
                token.Fault("item-publication-retirement-failed");
                lock (gate)
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "item-publication-retirement-failed");
                }
                throw;
            }
            finally { EndOperation(holder); }
        }
        internal bool IsItemPublicationCompleted(FrameSourceHandle source, FrameExecutionToken token)
        {
            lock (gate)
            {
                if (disposed || !ReferenceEquals(source.Owner, this) || !sources.TryGetValue(source.Source, out var holder)
                    || !ReferenceEquals(holder.Handle, source) || holder.Closing || holder.Updating || holder.InFlight != 0
                    || !ReferenceEquals(holder.CompletedItemPublication, token) || !ReferenceEquals(holder.SetToken, token)
                    || holder.CurrentSet is not { IsPublished: true } set || holder.Publication is not { } publication
                    || !publication.IsFor(set) || token.IsFaulted || token.RetirementSucceeded is not true)
                {
                    return false;
                }

                return publication.IsEmpty || publication.IsNormallyCompleted;
            }
        }
    }
}
