using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    internal sealed partial class FrameStateOwner
    {
        private Holder RequireRoot(FrameSourceHandle handle, FrameExecutionToken token)
        {
            ArgumentNullException.ThrowIfNull(token);
            var holder = Require(handle);
            if (!holder.Updating || holder.InFlight != 0 || holder.Preparing || holder.Thread != Environment.CurrentManagedThreadId
                || !ReferenceEquals(holder.Active, token) || token.Frame.Root != handle.Root || token.Frame.Source != handle.Source
                || token.IsFaulted || token.RetirementSucceeded is not null)
            {
                throw new InvalidOperationException("Transform work requires the exact open root Update.");
            }

            holder.Pending.RemoveAll(batch => batch.Completion.IsCompletedSuccessfully);
            var pending = AllPending(holder).Where(batch => !batch.Completion.IsCompletedSuccessfully).ToArray();
            if (pending.Length >= MaximumPendingBatches || pending.Any(batch => batch.Context != token.Context))
            {
                token.Fault("transform-admission-failed");
                MarkClosing(holder, "transform-admission-failed");
                throw new InvalidOperationException("Root pending capacity or execution context changed.");
            }
            return holder;
        }
        private bool IsOperationCurrent(Holder holder, FrameExecutionToken token, PreparedTransformFrameSet set)
        {
            if (!IsRegistered(holder))
            {
                return false;
            }

            CloseOnPendingFailure(holder);
            return !disposed && !holder.Closing && holder.Updating && ReferenceEquals(holder.Active, token)
                && holder.Thread == Environment.CurrentManagedThreadId && !token.IsFaulted && token.RetirementSucceeded is null
                && ReferenceEquals(holder.CurrentSet, set) && ReferenceEquals(holder.SetToken, token) && holder.InFlight == 1;
        }
        internal void StageTransform(FrameSourceHandle handle, FrameExecutionToken token, ITransformOutputLease borrowed)
            => StageCore(handle, token, set => set.Stage(borrowed));
        internal RetainedSharedFrameInput RetainSharedInput(FrameSourceHandle handle, FrameExecutionToken token, IFrameUse exactUse, ColorFrameInfo exactHeader)
        {
            ArgumentNullException.ThrowIfNull(exactUse);
            ArgumentNullException.ThrowIfNull(exactHeader);
            Holder holder;
            PreparedTransformFrameSet set;
            lock (gate)
            {
                holder = RequireRoot(handle, token);
                if (holder.Publication is not null || holder.CurrentSet is null || !ReferenceEquals(holder.SetToken, token))
                {
                    throw new InvalidOperationException("Root input requires its exact open staged set.");
                }

                set = holder.CurrentSet;
                holder.InFlight++;
            }
            RetainedSharedFrameInput? acquired = null;
            try
            {
                acquired = set.RetainSharedInput(exactUse, exactHeader);
                lock (gate)
                {
                    if (!IsOperationCurrent(holder, token, set))
                    {
                        throw new InvalidOperationException("Root closed during child retention.");
                    }
                }

                var result = acquired;
                acquired = null;
                return result;
            }
            catch (Exception failure)
            {
                token.Fault("root-input-retention-failed");
                lock (gate)
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "root-input-retention-failed");
                }
                try
                {
                    acquired?.Dispose();
                }
                catch (Exception cleanup)
                {
                    lock (gate)
                    {
                        holder.Failures.Add(cleanup);
                    }

                    throw new AggregateException("Root child retention and return failed.", failure, cleanup);
                }
                throw;
            }
            finally { EndOperation(holder); }
        }
        /// <summary>受け付けた独立参照は、FrameSet へ渡す前にソース側が拒否した場合も引き取ります。
        /// FrameSet を呼び出した時点で、参照の所有権が FrameSet に移ります。</summary>
        internal void StageManagedRetained(FrameSourceHandle handle, FrameExecutionToken token, ITransformOutputLease owned, IFrameUse exactUse)
        {
            ArgumentNullException.ThrowIfNull(owned);
            var transferred = false;
            try
            {
                StageCore(handle, token, set => { transferred = true; set.StageManagedRetained(owned, exactUse); });
            }
            catch (Exception failure)
            {
                if (!transferred)
                {
                    try
                    {
                        owned.Dispose();
                    }
                    catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
                }

                throw;
            }
        }
        private void StageCore(FrameSourceHandle handle, FrameExecutionToken token, Action<PreparedTransformFrameSet> stage)
        {
            Holder holder;
            PreparedTransformFrameSet set;
            lock (gate)
            {
                holder = RequireRoot(handle, token);
                if (holder.Publication is not null)
                {
                    throw new InvalidOperationException("Root transform publication already started.");
                }

                holder.CurrentSet ??= new(token.Frame, token.Context);
                holder.SetToken ??= token;
                if (!ReferenceEquals(holder.SetToken, token))
                {
                    throw new InvalidOperationException("Root frame set changed.");
                }

                set = holder.CurrentSet;
                holder.InFlight++;
            }
            try
            {
                stage(set);
                lock (gate)
                {
                    if (!IsOperationCurrent(holder, token, set))
                    {
                        throw new InvalidOperationException("Root closed during transform stage.");
                    }
                }
            }
            catch (Exception failure)
            {
                token.Fault("transform-stage-failed");
                lock (gate)
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "transform-stage-failed");
                }
                throw;
            }
            finally { EndOperation(holder); }
        }
        internal void PublishTransforms(FrameSourceHandle handle, FrameExecutionToken token)
        {
            Holder holder;
            PreparedTransformFrameSet set;
            lock (gate)
            {
                holder = RequireRoot(handle, token);
                holder.CurrentSet ??= new(token.Frame, token.Context);
                holder.SetToken ??= token;
                if ((retirementFactory is null && !holder.CurrentSet.IsEmpty) || holder.Publication is not null || !ReferenceEquals(holder.SetToken, token))
                {
                    throw new InvalidOperationException("Root publication has no factory or is already closed.");
                }

                set = holder.CurrentSet;
                holder.InFlight++;
                holder.Preparing = true;
            }
            FrameSetUpdatePublication? publication = null;
            PendingFrameUpdateBatch? pending = null;
            var registered = false;
            try
            {
                publication = set.PreparePublication();
                lock (gate)
                {
                    holder.Publication = publication;
                    if (!IsOperationCurrent(holder, token, set))
                    {
                        throw new InvalidOperationException("Root closed during publication preparation.");
                    }
                }
                if (publication.Failure is { } failure)
                {
                    throw new InvalidOperationException("Root publication failed.", failure);
                }

                if (!publication.IsEmpty)
                {
                    pending = publication.CreatePendingWithFactory(retirementFactory!);
                }

                lock (gate)
                {
                    if (!IsOperationCurrent(holder, token, set) || !ReferenceEquals(holder.Publication, publication)
                        || AllPending(holder).Count(batch => !batch.Completion.IsCompletedSuccessfully) >= MaximumPendingBatches)
                    {
                        throw new InvalidOperationException("Root closed before publication commit.");
                    }

                    if (pending is not null)
                    {
                        holder.Pending.Add(pending);
                        registered = true;
                    }
                }
            }
            catch (Exception failure)
            {
                token.Fault("transform-publication-failed");
                lock (gate)
                {
                    if (pending is not null && !registered)
                    {
                        // 有効な所有権は移行済みなので、EndUpdate から再入された場合もここに残す。
                        // CPU と実行中の操作の両方が終了してから引き渡す。
                        holder.Pending.Add(pending);
                        registered = true;
                    }
                    else if (publication is not null && pending is null)
                    {
                        publication.Fail(failure);
                        holder.FailedPublications.Add(publication);
                    }
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "transform-publication-failed");
                }
                throw;
            }
            finally
            {
                if (registered)
                {
                    _ = ObservePendingAsync(holder, pending!);
                }

                lock (gate)
                {
                    holder.Preparing = false;
                }

                EndOperation(holder);
            }
        }
        private void EndOperation(Holder holder)
        {
            lock (gate)
            {
                holder.InFlight--;
            }

            StartClosing(holder);
        }
    }
}
