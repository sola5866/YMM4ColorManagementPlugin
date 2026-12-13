using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.Updates;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.State
{
    /// <summary>ソースの保持元を管理する一つの表です。ネイティブの構成は中核が観測します。
    /// この型は対応するフレーム識別子を発行し、ルート Update の受け付けを調停します。ネイティブ操作や GPU 操作の権限は発行しません。</summary>
    internal sealed partial class FrameStateOwner : IDisposable
    {
        private readonly object gate = new();
        private readonly Dictionary<HostObjectId, Holder> sources = [];
        private long generation;
        private bool disposed;
        private readonly IFrameUpdateRetirementFactory? retirementFactory;
        private readonly IFrameDrawRetirementFactory? drawFactory;
        internal FrameStateOwner(IFrameUpdateRetirementFactory? retirementFactory = null, IFrameDrawRetirementFactory? drawFactory = null)
        {
            this.retirementFactory = retirementFactory;
            this.drawFactory = drawFactory;
        }
        private sealed class Holder(FrameSourceHandle handle)
        {
            internal FrameSourceHandle Handle { get; } = handle;
            internal bool Updating;
            internal int Thread;
            internal FrameExecutionToken? Active;
            internal bool Closing, CleanupStarted;
            internal readonly List<PendingFrameUpdateBatch> Pending = [];
            internal PreparedTransformFrameSet? CurrentSet;
            internal FrameExecutionToken? SetToken;
            internal FrameSetUpdatePublication? Publication;
            internal FrameExecutionToken? CompletedItemPublication;
            internal FrameSetUpdateCleanup? UnpublishedCleanup;
            internal CompositeFrameInfo? CompositeInfo;
            internal IFrameUse? CompositeUse;
            internal bool NativeGraphComposite;
            internal int CompositeThread;
            internal int InFlight;
            internal readonly HashSet<FrameSourceRead> Readers = [];
            internal FrameSourceRead? GraphDrawRead;
            internal GraphDrawCompletion? DrawCompletion;
            internal readonly HashSet<FramePublicationMutationGuard> MutationGuards = [];
            internal readonly HashSet<FrameItemUpdateBatch> ItemBatches = [];
            internal readonly HashSet<FrameUpdateClaim> Claims = [];
            internal FrameUpdateClaim? DrawCreating;
            internal YMM4ColorManagementPlugin.ColorPipeline.Effects.ManagedEffectTransaction? EffectTransaction;
            internal readonly List<YMM4ColorManagementPlugin.ColorPipeline.Effects.ManagedEffectTransaction> FailedEffects = [];
            internal readonly List<CaptureOperation> FailedCaptures = [];
            internal bool Preparing;
            internal readonly List<FrameSetUpdatePublication> FailedPublications = [];
            internal readonly List<Exception> Failures = [];
        }
        internal FrameSourceHandle OpenSource(HostObjectId root, HostObjectId source)
        {
            if (!root.IsValid || !source.IsValid || root.HostGeneration != source.HostGeneration)
            {
                throw new ArgumentException("Invalid root/source identity.");
            }

            var handle = new FrameSourceHandle(this, root, source);
            var holder = new Holder(handle);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!sources.TryAdd(source, holder))
                {
                    throw new InvalidOperationException("Source is already registered.");
                }
            }
            return handle;
        }
        internal FrameExecutionToken? BeginUpdate(FrameSourceHandle handle, string usage, long sequence, TimeSpan position, ExecutionContextStamp context)
        {
            ArgumentNullException.ThrowIfNull(usage);
            if (sequence < 0 || !context.IsValid)
            {
                throw new ArgumentException("Invalid Update facts.");
            }

            Holder holder;
            FrameExecutionToken? token = null;
            PreparedTransformFrameSet? previous;
            lock (gate)
            {
                holder = Require(handle);
                if (holder.Updating || holder.InFlight != 0 || holder.Readers.Count != 0 || holder.MutationGuards.Count != 0)
                {
                    throw new InvalidOperationException("Concurrent, retained or recursive root Update is not supported.");
                }

                if (FrameExecutionToken.ResolveDomain(usage) is { } domain)
                {
                    var next = checked(generation + 1);
                    token = new(new(handle.Root, handle.Source, domain, next, sequence, position), context, usage);
                    generation = next;
                }
                holder.Updating = true;
                holder.Thread = Environment.CurrentManagedThreadId;
                holder.Active = token;
                holder.CompositeInfo = null;
                holder.CompositeUse = null;
                holder.NativeGraphComposite = false;
                previous = holder.CurrentSet;
                if (previous is null)
                {
                    return token;
                }

                holder.InFlight++;
            }
            try
            {
                previous.RevokeAndDispose();
                lock (gate)
                {
                    CloseOnPendingFailure(holder);
                    if (disposed || holder.Closing || !holder.Updating || !ReferenceEquals(holder.Active, token))
                    {
                        throw new InvalidOperationException("Root closed during previous frame revocation.");
                    }

                    holder.CurrentSet = null;
                    holder.SetToken = null;
                    holder.DrawCompletion = null;
                    holder.Publication = null;
                }
                return token;
            }
            catch (Exception failure)
            {
                token?.Fault("frame-revocation-failed");
                lock (gate)
                {
                    holder.Failures.Add(failure);
                    MarkClosing(holder, "frame-revocation-failed");
                    // Begin が失敗した時点では FrameExecutionScope が取り消し用のハンドルをまだ作っていない。
                    holder.Updating = false;
                    holder.Active = null;
                    holder.Thread = 0;
                }
                throw;
            }
            finally { EndOperation(holder); }
        }
        internal void ValidateSource(FrameSourceHandle handle)
        {
            lock (gate)
            {
                Require(handle);
            }
        }
        internal void BeginNestedUpdate(FrameSourceHandle handle, FrameExecutionToken? rootToken)
        {
            lock (gate)
            {
                var holder = Require(handle);
                if (holder.Updating || holder.InFlight != 0 || holder.Readers.Count != 0 || holder.MutationGuards.Count != 0)
                {
                    throw new InvalidOperationException("Concurrent, retained or recursive source Update is not supported.");
                }

                holder.Updating = true;
                holder.Thread = Environment.CurrentManagedThreadId;
                holder.Active = rootToken;
            }
        }
        internal void EndUpdate(FrameSourceHandle handle, FrameExecutionToken? exactToken)
        {
            Holder holder;
            lock (gate)
            {
                // 全体を Dispose した後も、終了処理中は当該 CPU 操作を有効に保つ。
                if (!sources.TryGetValue(handle.Source, out holder!) || !ReferenceEquals(holder.Handle, handle))
                {
                    return;
                }

                if (!holder.Updating || !ReferenceEquals(holder.Active, exactToken) || holder.Thread != Environment.CurrentManagedThreadId || holder.ItemBatches.Count != 0)
                {
                    throw new InvalidOperationException("Root Update closure differs from its exact token/thread.");
                }

                if (holder.CurrentSet is { IsPublished: false } && ReferenceEquals(holder.SetToken, exactToken) && holder.InFlight == 0)
                {
                    MarkClosing(holder, "unpublished-root-update");
                }

                holder.Updating = false;
                holder.Active = null;
                holder.Thread = 0;
            }
            StartClosing(holder);
        }
        internal bool IsCurrent(FrameSourceHandle handle, FrameExecutionToken token)
            => GetUpdateRejection(handle, token) is null;
        internal string? GetUpdateRejection(FrameSourceHandle handle, FrameExecutionToken token)
        {
            lock (gate)
            {
                if (disposed || !ReferenceEquals(handle.Owner, this))
                {
                    return "frame-owner-unavailable";
                }

                if (!sources.TryGetValue(handle.Source, out var holder) || !ReferenceEquals(holder.Handle, handle))
                {
                    return "frame-source-replaced";
                }

                CloseOnPendingFailure(holder);
                if (holder.Closing)
                {
                    return "frame-source-closing";
                }

                if (!holder.Updating)
                {
                    return "frame-update-ended";
                }

                if (!ReferenceEquals(holder.Active, token))
                {
                    return "frame-token-replaced";
                }

                if (holder.Thread != Environment.CurrentManagedThreadId)
                {
                    return "frame-update-thread";
                }

                if (token.Frame.Source != handle.Source || token.Frame.Root != handle.Root)
                {
                    return "frame-token-source-mismatch";
                }

                if (token.IsFaulted)
                {
                    return "frame-token-faulted";
                }

                if (token.RetirementSucceeded is not null)
                {
                    return "frame-retirement-published";
                }

                return null;
            }
        }
        internal bool IsPublishedFrame(FrameSourceHandle handle, FrameStamp frame, ExecutionContextStamp context)
        {
            lock (gate)
            {
                if (disposed || !ReferenceEquals(handle.Owner, this) || !sources.TryGetValue(handle.Source, out var holder) || !ReferenceEquals(holder.Handle, handle))
                {
                    return false;
                }

                CloseOnPendingFailure(holder);
                return !holder.Closing && !holder.Updating && holder.InFlight == 0 && holder.CurrentSet is { IsPublished: true } &&
                    holder.SetToken is { } token && !token.IsFaulted && token.RetirementSucceeded is not false && token.Frame == frame && token.Context == context;
            }
        }
        internal void CloseSource(FrameSourceHandle handle)
        {
            ArgumentNullException.ThrowIfNull(handle);
            if (!ReferenceEquals(handle.Owner, this))
            {
                throw new InvalidOperationException("Foreign source handle.");
            }

            Holder holder;
            lock (gate)
            {
                if (!sources.TryGetValue(handle.Source, out holder!) || !ReferenceEquals(holder.Handle, handle))
                {
                    return;
                }

                MarkClosing(holder, "source-disposed");
            }
            StartClosing(holder);
        }
        private Holder Require(FrameSourceHandle handle)
        {
            ArgumentNullException.ThrowIfNull(handle);
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!ReferenceEquals(handle.Owner, this) || !sources.TryGetValue(handle.Source, out var holder)
                || !ReferenceEquals(holder.Handle, handle) || holder.Closing)
            {
                throw new InvalidOperationException("Foreign, stale or closed source handle.");
            }
            // 非同期の監視側が先にロックを取れない場合も、受け付けを閉じる。
            CloseOnPendingFailure(holder);
            if (holder.Closing)
            {
                throw new InvalidOperationException("Pending source ownership closure failed.");
            }
            return holder;
        }
        internal void CloseAndCaptureSourceClosures(out Task[] proofs)
        {
            Holder[] closing;
            lock (gate)
            {
                proofs = sources.Values.Select(holder => holder.Handle.Closure).ToArray();
                if (disposed)
                {
                    return;
                }

                disposed = true;
                closing = sources.Values.ToArray();
                foreach (var holder in closing)
                {
                    MarkClosing(holder, "provider-stopped");
                }
            }
            foreach (var holder in closing)
            {
                StartClosing(holder);
            }
        }
        public void Dispose() => CloseAndCaptureSourceClosures(out _);
    }
    internal sealed class FrameSourceHandle(FrameStateOwner owner, HostObjectId root, HostObjectId source)
    {
        private int normalGpuClosure;
        internal bool ClosedWithNormalGpuProof => Volatile.Read(ref normalGpuClosure) != 0 && Closure.IsCompletedSuccessfully;
        internal void RecordNormalGpuClosure() => Volatile.Write(ref normalGpuClosure, 1);
        internal readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Closure => closed.Task;
        internal FrameStateOwner Owner { get; } = owner;
        internal HostObjectId Root { get; } = root;
        internal HostObjectId Source { get; } = source;
    }
}
