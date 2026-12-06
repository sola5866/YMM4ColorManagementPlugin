using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Video
{
    /// <summary>一つの中核世代で、生成処理、返却済みソース、返却前に失敗したソースの後片付け結果を管理します。</summary>
    internal sealed class VideoSourceCreationOwner
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<VideoSourceCreationOwner> retained = [];
        private readonly object gate = new();
        private static readonly Func<bool> AlwaysAccept = () => true;
        private readonly IResourceMemoryHost memory;
        private readonly HashSet<Task> tasks = new(ReferenceEqualityComparer.Instance);
        private static readonly object SourceClaim = new();
        private readonly ConditionalWeakTable<object, object> sources = new();
        private readonly List<Exception> failures = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource cpuClosure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int factories, pending;
        private bool closing;
        internal VideoSourceCreationOwner(long generation, IResourceMemoryHost memory)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(generation);
            Generation = generation;
            this.memory = memory ?? throw new ArgumentNullException(nameof(memory));
        }
        internal long Generation
        {
            get;
        }
        internal Task Completion => completion.Task;
        internal Task CpuClosure => cpuClosure.Task;

        internal bool TryBegin(object plugin, object adapter, object nativeContext, VideoInputPolicy policy, out Factory? factory,
            Func<bool>? receiverCurrent = null, CancellationToken cancellation = default)
        {
            ArgumentNullException.ThrowIfNull(plugin);
            ArgumentNullException.ThrowIfNull(adapter);
            ArgumentNullException.ThrowIfNull(nativeContext);
            ArgumentNullException.ThrowIfNull(policy);
            lock (gate)
            {
                factory = null;
                if (closing || cancellation.IsCancellationRequested)
                {
                    return false;
                }

                factories = checked(factories + 1);
                factory = new(this, plugin, adapter, nativeContext, policy, receiverCurrent ?? AlwaysAccept, cancellation);
                return true;
            }
        }

        internal Task Stop()
        {
            lock (gate)
            {
                if (closing)
                {
                    return Completion;
                }

                closing = true;
                lock (retentionGate)
                {
                    retained.Add(this);
                }

                Finish();
                return Completion;
            }
        }

        private void Track(Factory factory, Task task)
        {
            ArgumentNullException.ThrowIfNull(task);
            var observe = false;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(factory.closed, factory);
                factory.cleanup.Add(task);
                if (tasks.Add(task))
                {
                    pending = checked(pending + 1);
                    observe = true;
                }
            }
            if (observe)
            {
                _ = Observe(task);
            }
        }
        private ICpuResourceMemoryAllocation ReserveCpu(Factory factory, long bytes, string purpose)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(factory.closed, factory);
                factory.Context.CancellationToken.ThrowIfCancellationRequested();
                return (memory.CpuMemory ?? throw new NotSupportedException("Video source CPU memory budget unavailable."))
                    .Reserve(bytes, purpose);
            }
        }

        private async Task Observe(Task task)
        {
            Exception? failure = null;
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }
            lock (gate)
            {
                if (failure is not null)
                {
                    failures.Add(failure);
                }

                pending--;
                Finish();
            }
        }
        private void Finish()
        {
            if (!closing || factories != 0)
            {
                return;
            }

            cpuClosure.TrySetResult();
            if (pending != 0 || completion.Task.IsCompleted)
            {
                return;
            }

            if (failures.Count != 0)
            {
                completion.TrySetException(new AggregateException("Video generation cleanup was not proven.", failures));
                return; // 後片付けに失敗した場合は、該当世代とその予算を管理する所有者を保持する。
            }
            completion.TrySetResult();
            lock (retentionGate)
            {
                retained.Remove(this);
            }
        }

        internal sealed class SourceAlreadyOwnedException : InvalidOperationException
        {
            internal SourceAlreadyOwnedException() : base("Video source already has native ownership.") { }
        }

        internal sealed class Factory : IDisposable
        {
            private readonly VideoSourceCreationOwner owner;
            internal readonly HashSet<Task> cleanup = new(ReferenceEqualityComparer.Instance);
            internal bool closed;
            private bool adopted;
            private readonly Func<bool> receiverCurrent;
            internal Factory(VideoSourceCreationOwner owner, object plugin, object adapter, object nativeContext,
                VideoInputPolicy policy, Func<bool> receiverCurrent, CancellationToken cancellation)
            {
                this.owner = owner;
                Plugin = plugin;
                Adapter = adapter;
                NativeContext = nativeContext;
                this.receiverCurrent = receiverCurrent;
                Context = new(cancellation, task => owner.Track(this, task), owner.memory, policy,
                    (bytes, purpose) => owner.ReserveCpu(this, bytes, purpose));
            }
            internal object Plugin
            {
                get;
            }
            internal object Adapter
            {
                get;
            }
            internal object NativeContext
            {
                get;
            }
            internal VideoFileSourceCreationContext Context
            {
                get;
            }

            /// <summary>採用に成功した場合、ネイティブ資源の所有権は標準ファクトリーに移ります。この監視側は引き取りません。</summary>
            internal bool TryAdopt(IColorManagedVideoFileSource source)
                => Adopt(source, () => source.Completion);

            internal bool TryAdoptStandard(object source, Func<Task> getCompletion)
                => Adopt(source, getCompletion);

            internal bool ReceiverCurrent => !Context.CancellationToken.IsCancellationRequested && receiverCurrent();

            private bool Adopt(object source, Func<Task> getCompletion)
            {
                ArgumentNullException.ThrowIfNull(source);
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (adopted)
                    {
                        throw new InvalidOperationException("Factory already returned a source.");
                    }

                    if (!owner.sources.TryAdd(source, SourceClaim))
                    {
                        throw new SourceAlreadyOwnedException();
                    }

                    adopted = true;
                }
                Task proof;
                try
                {
                    proof = getCompletion() ?? throw new InvalidOperationException("Video source completion is absent.");
                }
                catch (Exception error)
                {
                    // ソースはすでに保持している。
                    // 外部のプロパティー取得に失敗した場合、Dispose が戻っても資源の使用終了は確認できない。
                    owner.Track(this, Task.FromException(new InvalidOperationException("Video source cleanup proof is unavailable.", error)));
                    throw;
                }
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    // 新規受付が閉じた後も、受け取り側が有効なら同じ生成結果を渡す。
                    owner.Track(this, proof);
                    return ReceiverCurrent;
                }
            }
            internal void RequireSafeFallback()
            {
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    if (owner.closing || Context.CancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(Context.CancellationToken);
                    }

                    if (adopted || cleanup.Any(task => !task.IsCompletedSuccessfully))
                    {
                        throw new InvalidOperationException("Video factory cleanup is not complete; fallback is unavailable.");
                    }
                }
            }
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    closed = true;
                    owner.factories--;
                    owner.Finish();
                }
            }
        }
    }
}
