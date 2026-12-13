using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        internal bool TryBeginRead(FrameSourceHandle handle, FrameStamp frame, ExecutionContextStamp context, out FrameSourceRead? read, bool allowUnavailable = false)
            => TryBeginReadCore(handle, frame, context, out read, allowUnavailable);

        internal bool TryBeginCompletedItemImport(FrameItemUpdateBatch batch, FrameSourceHandle handle, FrameExecutionToken token, out FrameSourceRead? read)
            => TryBeginReadCore(handle, token.Frame, token.Context, out read, allowUnavailable: false, batch, token);

        private bool TryBeginReadCore(FrameSourceHandle handle, FrameStamp frame, ExecutionContextStamp context, out FrameSourceRead? read,
            bool allowUnavailable, FrameItemUpdateBatch? batch = null, FrameExecutionToken? itemToken = null)
        {
            read = null;
            Holder holder;
            FrameSourceRead reserved;
            lock (gate)
            {
                if (allowUnavailable && (disposed || !ReferenceEquals(handle.Owner, this) || !sources.TryGetValue(handle.Source, out var known)
                    || !ReferenceEquals(known.Handle, handle) || known.Closing))
                {
                    return false;
                }

                holder = Require(handle);
                if (holder.Updating || holder.InFlight != 0 || holder.Readers.Any(value => value.Thread == Environment.CurrentManagedThreadId)
                    || holder.CurrentSet is not { IsPublished: true } set || holder.SetToken is not { } token
                    || token.Frame != frame || token.Context != context || token.IsFaulted || token.RetirementSucceeded is false
                    || batch is not null && (!ReferenceEquals(itemToken, token) || !CanImportCompletedItem(batch, holder, token)))
                {
                    return false;
                }

                reserved = new(this, handle, set, token, readTicketsOnDemand: batch is not null);
                // 後発の読取りが始まった時点で、先の描画完了点は退役には使えない。
                holder.DrawCompletion = null;
                holder.GraphDrawRead = holder.Readers.Count == 0 ? reserved : null;
                holder.Readers.Add(reserved);
            }
            try
            {
                // 並列ワーカーの合流では、実際に親へ渡す FP32 出力にだけ、借用時に許可を発行する。
                if (batch is null)
                {
                    reserved.Set.AcquireReadTickets(frame, context, reserved.OwnedTickets.Add);
                }
                lock (gate)
                {
                    reserved.Ready = true;
                    if (!CanCommitRead(holder, reserved))
                    {
                        throw new InvalidOperationException("Source closed during read acquisition.");
                    }
                }
                read = reserved;
                return true;
            }
            catch (Exception failure)
            {
                lock (gate)
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "source-read-acquisition-failed");
                }
                try
                {
                    EndRead(reserved);
                }
                catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                throw;
            }
        }
        internal bool CanCommitRead(FrameSourceRead read)
        {
            lock (gate)
            {
                if (!ReferenceEquals(read.Owner, this) || !sources.TryGetValue(read.Source.Source, out var holder)
                    || !ReferenceEquals(holder.Handle, read.Source))
                {
                    return false;
                }

                return CanCommitRead(holder, read);
            }
        }
        private bool CanCommitRead(Holder holder, FrameSourceRead read)
        {
            CloseOnPendingFailure(holder);
            return !disposed && !holder.Closing && !holder.Updating
                && (holder.InFlight == 0 || holder.InFlight == 1 && ReferenceEquals(holder.DrawCreating?.Read, read))
                && holder.Readers.Contains(read) && read.Ready && !read.Ended && read.Thread == Environment.CurrentManagedThreadId
                && ReferenceEquals(holder.CurrentSet, read.Set) && ReferenceEquals(holder.SetToken, read.Token)
                && read.Set.IsPublished && !read.Token.IsFaulted && read.Token.RetirementSucceeded is not false;
        }
        internal void EndRead(FrameSourceRead read)
        {
            Holder holder;
            lock (gate)
            {
                if (!ReferenceEquals(read.Owner, this) || !sources.TryGetValue(read.Source.Source, out holder!)
                    || !ReferenceEquals(holder.Handle, read.Source) || !holder.Readers.Contains(read))
                {
                    return;
                }

                if (read.Thread != Environment.CurrentManagedThreadId)
                {
                    var failure = new SynchronizationLockException("Source read must close on its acquiring thread.");
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "source-read-thread-failed");
                    throw failure;
                }
                if (read.Ended)
                {
                    return;
                }

                if (ReferenceEquals(holder.GraphDrawRead, read))
                {
                    holder.GraphDrawRead = null;
                }

                read.Ended = true;
            }
            var errors = new List<Exception>();
            foreach (var ticket in read.OwnedTickets)
            {
                try
                {
                    ticket.Dispose();
                }
                catch (Exception failure) { errors.Add(failure); }
            }

            lock (gate)
            {
                if (errors.Count == 0)
                {
                    holder.Readers.Remove(read);
                    read.OwnedTickets.Clear();
                }
                else
                {
                    holder.Failures.AddRange(errors);
                    MarkClosing(holder, "source-read-closure-failed");
                    // チケットが CPU 利用権を持ち続ける場合がある。この読取りと対応するソース保持元を残す。
                    var causes = new List<Exception>(holder.Failures);
                    foreach (var record in holder.FailedPublications)
                    {
                        if (record.Failure is { } failure)
                        {
                            causes.Add(failure);
                        }
                    }

                    foreach (var batch in AllPending(holder))
                    {
                        if (batch.Completion.Exception is { } failures)
                        {
                            causes.AddRange(failures.Flatten().InnerExceptions);
                        }
                        else if (batch.Completion.IsCanceled)
                        {
                            causes.Add(new TaskCanceledException(batch.Completion));
                        }
                    }

                    holder.Handle.closed.TrySetException(new AggregateException("Source read ownership retained.", causes));
                }
            }
            StartClosing(holder);
            if (errors.Count != 0)
            {
                throw new AggregateException("Source read cleanup failed.", errors);
            }
        }
    }

    /// <summary>取得したスレッドが行う一回の CPU 読取りです。すべての論理チケットが閉じるまでソースの保持元に残ります。
    /// ネイティブ参照の保持と GPU 完了の確認は、後続の描画側の利用者が担当します。</summary>
    internal sealed class FrameSourceRead(FrameStateOwner owner, FrameSourceHandle source, PreparedTransformFrameSet set, FrameExecutionToken token,
        bool readTicketsOnDemand = false) : IDisposable, IFrameDrawReadAuthority
    {
        internal FrameStateOwner Owner { get; } = owner;
        internal FrameSourceHandle Source { get; } = source;
        internal PreparedTransformFrameSet Set { get; } = set;
        internal FrameExecutionToken Token { get; } = token;
        internal int Thread { get; } = Environment.CurrentManagedThreadId;
        internal bool Ready, Ended;
        internal List<IFrameReadTicket> OwnedTickets { get; } = [];
        internal IReadOnlyList<IFrameReadTicket> Tickets => OwnedTickets.AsReadOnly();
        internal bool CanCommitNative => Owner.CanCommitRead(this);
        internal FramePublicationMutationGuard PinCompletedItemGraph() => Owner.PinCompletedItemGraph(this);
        internal RetainedSharedFrameInput RetainPublishedInput(IFrameUse use, ColorFrameInfo exactHeader, out IFrameReadTicket borrowedTicket)
        {
            if (!CanCommitNative || use is not IFrameUseOwner owner)
            {
                throw new InvalidOperationException("Published input requires its exact open source read.");
            }

            var output = Set.BorrowPublished(use, exactHeader) ?? throw new InvalidOperationException("Published input is outside the exact source set.");
            var ticket = RequirePublishedInputTicket(owner);
            var retained = RetainedSharedFrameInput.Acquire(output, exactHeader, use);
            try
            {
                if (!owner.IsReadTicketOpen(ticket) || !CanCommitNative)
                {
                    throw new InvalidOperationException("Published input changed during retention.");
                }

                borrowedTicket = ticket;
                return retained;
            }
            catch (Exception primary)
            {
                try
                {
                    retained.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        private IFrameReadTicket RequirePublishedInputTicket(IFrameUseOwner use)
        {
            IFrameReadTicket? ticket = null;
            foreach (var owned in OwnedTickets)
            {
                if (!use.IsReadTicketOpen(owned))
                {
                    continue;
                }

                if (ticket is not null)
                {
                    throw new InvalidOperationException("Published input has more than one owned read ticket.");
                }

                ticket = owned;
            }

            if (ticket is null && readTicketsOnDemand)
            {
                bool accepted;
                try
                {
                    accepted = use.TryBeginRead(Token.Frame, Token.Context, out ticket);
                }
                finally
                {
                    // 照合で拒否した場合も、発行済みの許可は読み取りスコープが返却する。
                    if (ticket is not null)
                    {
                        OwnedTickets.Add(ticket);
                    }
                }

                if (!accepted || ticket is null || ticket.Frame != Token.Frame || ticket.Context != Token.Context || !use.IsReadTicketOpen(ticket))
                {
                    throw new InvalidOperationException("Item output did not issue its exact read ticket.");
                }
            }

            return ticket ?? throw new InvalidOperationException("Published input has no owned read ticket.");
        }
        FrameStamp IFrameNativeReadAuthority.Frame => Token.Frame;
        ExecutionContextStamp IFrameNativeReadAuthority.Context => Token.Context;
        bool IFrameNativeReadAuthority.IsCurrent => CanCommitNative;
        public void Dispose() => Owner.EndRead(this);
    }
}
