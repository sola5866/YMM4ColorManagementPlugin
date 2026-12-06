using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorPipeline.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Preview
{
    /// <summary>読取り要求、ルートのコールバック登録、CPU キャッシュを管理します。
    /// グラフとメタデータは引き続き FrameStateOwner が一元管理します。キャプチャーは中核から受け取ります。
    /// この型のロック中はネイティブ処理やプロバイダーのコールバックを実行しません。</summary>
    internal sealed class CompositeFrameProvider(FrameStateOwner frameOwner, ICompositeFramePresenter presenter,
        CompositeFrameCaptureFactory createCapture, Func<long>? clock = null, Func<Action, int, IDisposable>? schedule = null, ICpuResourceMemoryBudget? cpuMemory = null)
        : ICompositeFrameProvider, ICompositeFrameRootRegistrar, IDisposable
    {
        private readonly FrameStateOwner frames = frameOwner;
        private readonly object gate = new();
        private readonly Dictionary<HostObjectId, Root> roots = [];
        private readonly HashSet<Reader> readers = [];
        private readonly List<Pending> captures = [];
        private readonly Func<long> now = clock ?? (() => Environment.TickCount64);
        private readonly Func<Action, int, IDisposable> scheduleWake = schedule ?? ((action, delay) => new Timer(_ => action(), null, delay, Timeout.Infinite));
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static readonly object retentionGate = new(); private static readonly HashSet<object> failed = [];
        private readonly List<Exception> failures = [];
        private bool stopped, cleanupStarted; private int calls;
        internal Task Completion => completion.Task;
        internal int SubmittedCaptureCount
        {
            get; private set;
        }
        private sealed class Root(CompositeFrameProvider owner, HostObjectId source, ExecutionContextStamp context, Func<bool> draw) : ICompositeFrameRootRegistration
        {
            internal readonly HostObjectId Source = source; internal readonly ExecutionContextStamp Context = context;
            internal readonly int Thread = Environment.CurrentManagedThreadId; internal readonly Func<bool> Draw = draw;
            internal bool Active = true, Pumping, WakeQueued, Waking; internal long LastCapture = long.MinValue, LastWake = long.MinValue;
            internal CompositeFrameInfo? CachedInfo; internal CompositeSnapshotPixels? Cached; internal IDisposable? Timer;
            public CompositeFrameStatus PumpBeforeDraw(ExecutionContextStamp context) => owner.Pump(this, context);
            public void Dispose() => owner.RemoveRoot(this);
        }
        private sealed class Pending(Root root, CompositeFrameInfo info, ICompositeFrameCapture capture, IResourceMemoryAllocation cpu, long deadline, Dictionary<Reader, long> waiters)
        {
            internal readonly Root Root = root; internal readonly CompositeFrameInfo Info = info; internal readonly ICompositeFrameCapture Capture = capture;
            internal IResourceMemoryAllocation? Cpu = cpu; internal readonly long Deadline = deadline;
            internal readonly Dictionary<Reader, long> Waiters = waiters;
        }
        private sealed class CpuReservation(IDisposable counter, IResourceMemoryAllocation? physical) : IResourceMemoryAllocation
        {
            public void Commit() => physical?.Commit();
            public void Isolate() => physical?.Isolate();
            public void Dispose()
            {
                try
                {
                    physical?.Dispose();
                }
                finally { counter.Dispose(); }
            }
        }
        private bool TryReserveCpu(int length, out IResourceMemoryAllocation? reservation)
        {
            reservation = null;
            if (!CompositeSnapshotBudget.Process.TryReserve(length, false, out var counter))
            {
                return false;
            }

            IResourceMemoryAllocation? physical = null;
            try
            {
                physical = cpuMemory?.Reserve(length, "requested-composite-snapshot");
                reservation = new CpuReservation(counter!, physical);
                counter = null;
                physical = null;
                return true;
            }
            finally { try { physical?.Dispose(); } finally { counter?.Dispose(); } }
        }
        private sealed class SnapshotEntry
        {
            internal CompositeFrameCpuSnapshot Snapshot = null!;
        }
        private bool Active(Root root) => !stopped && root.Active && roots.TryGetValue(root.Source, out var exact) && ReferenceEquals(root, exact);
        private CompositeFrameMetadata? Current(Root root)
        {
            var observation = Active(root) ? frames.ObserveCompositeMetadata(root.Source) : null;
            return observation?.Info.Usage is "Playing" or "Paused" ? observation : null;
        }
        private static bool Same(CompositeFrameInfo a, CompositeFrameInfo b) => FrameBorrow.Matches(a.Info, b.Info) && a.OutputIntentGeneration == b.OutputIntentGeneration;
        public CompositeFrameStatus TryGetSources(out IReadOnlyList<HostObjectId> sources)
        {
            lock (gate)
            {
                sources = [];
                if (stopped)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                sources = roots.Values.Where(root => Current(root) is not null).Select(root => root.Source).ToArray();
                return CompositeFrameStatus.Success;
            }
        }
        public CompositeFrameStatus TryGetCurrentFrame(HostObjectId source, out CompositeFrameInfo? info)
        {
            lock (gate)
            {
                info = null;
                if (stopped)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (!roots.ContainsKey(source))
                {
                    return CompositeFrameStatus.Unavailable;
                }

                var observed = frames.ObserveCompositeMetadata(source);
                if (observed is null)
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (observed.Info.Usage is not ("Playing" or "Paused"))
                {
                    return CompositeFrameStatus.UnsupportedStage;
                }

                calls++;
            }
            try
            {
                var status = ReadMetadata(source, out info);
                lock (gate)
                {
                    if (stopped)
                    {
                        info = null;
                        return CompositeFrameStatus.ProviderStopped;
                    }
                }

                if (status == CompositeFrameStatus.Success && info?.Usage is not ("Playing" or "Paused"))
                {
                    info = null;
                    return CompositeFrameStatus.UnsupportedStage;
                }
                return status;
            }
            finally { Exit(); }
        }
        private CompositeFrameStatus ReadMetadata(HostObjectId source, out CompositeFrameInfo? info)
        {
            info = null;
            var observed = frames.ObserveCompositeMetadata(source);
            if (observed is null)
            {
                return CompositeFrameStatus.Unavailable;
            }

            if (!observed.NativePreview)
            {
                return presenter.TryGetCurrentFrame(source, out info);
            }
            // 確定済みメタデータは画像利用の権限を含まない。
            // 最新フレームの情報を読むだけなら、ネイティブの画像評価や入力チケットは不要。
            info = observed.Info;
            return CompositeFrameStatus.Success;
        }
        public CompositeFrameStatus TryRegisterRoot(HostObjectId source, Func<bool> requestDraw, out ICompositeFrameRootRegistration? registration)
        {
            ArgumentNullException.ThrowIfNull(requestDraw);
            registration = null;
            lock (gate)
            {
                if (stopped)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }
            }

            var observed = frames.ObserveCompositeMetadata(source);
            if (observed is null)
            {
                return CompositeFrameStatus.Unavailable;
            }

            if (observed.Info.Usage is not ("Playing" or "Paused"))
            {
                return CompositeFrameStatus.UnsupportedStage;
            }

            if (observed.OwnerThread != Environment.CurrentManagedThreadId)
            {
                return CompositeFrameStatus.WrongThread;
            }

            lock (gate)
            {
                if (stopped)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (roots.ContainsKey(source))
                {
                    return CompositeFrameStatus.Busy;
                }

                var root = new Root(this, source, observed.Info.Info.Context, requestDraw);
                roots.Add(source, root);
                registration = root;
                return CompositeFrameStatus.Success;
            }
        }
        public CompositeFrameStatus TryRegisterReader(out ICompositeFrameSnapshotReader? reader)
        {
            lock (gate)
            {
                reader = null;
                if (stopped)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (!CompositeSnapshotBudget.Process.TryRegisterReader(out var reservation))
                {
                    return CompositeFrameStatus.ResourceLimit;
                }

                try
                {
                    var created = new Reader(this, reservation!);
                    readers.Add(created);
                    reader = created;
                    return CompositeFrameStatus.Success;
                }
                catch { reservation!.Dispose(); throw; }
            }
        }
        private CompositeFrameStatus Pump(Root root, ExecutionContextStamp context)
        {
            lock (gate)
            {
                if (stopped)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (!Active(root))
                {
                    return CompositeFrameStatus.Unavailable;
                }

                if (root.Thread != Environment.CurrentManagedThreadId)
                {
                    return CompositeFrameStatus.WrongThread;
                }

                if (context != root.Context)
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                if (root.Pumping)
                {
                    return CompositeFrameStatus.Busy;
                }

                root.Pumping = true;
                calls++;
            }
            try
            {
                ExpireCaptures(root, true);
                Pending[] pending;
                lock (gate)
                {
                    Expire();
                    pending = captures.Where(item => ReferenceEquals(item.Root, root)).ToArray();
                }
                foreach (var item in pending)
                {
                    bool wanted;
                    lock (gate)
                    {
                        wanted = Active(root) && now() < item.Deadline && readers.Any(reader => ReferenceEquals(reader.PendingRoot, root));
                    }

                    var status = item.Capture.Poll(wanted, out var bytes);
                    if (status is CompositeFrameStatus.Busy or CompositeFrameStatus.WrongThread)
                    {
                        continue;
                    }

                    CompositeSnapshotPixels? pixels = null;
                    try
                    {
                        if (bytes is not null)
                        {
                            item.Cpu!.Commit();
                        }

                        if (status == CompositeFrameStatus.Success && bytes is not null && bytes.Length == checked(item.Info.Info.Storage.Width * item.Info.Info.Storage.Height * 16))
                        {
                            pixels = new(bytes, item.Cpu!);
                            item.Cpu = null;
                        }
                        else if (status == CompositeFrameStatus.Success)
                        {
                            status = CompositeFrameStatus.InvalidPixels;
                        }

                        lock (gate)
                        {
                            captures.Remove(item);
                            Expire();
                            var current = Current(root);
                            if (current is null || !Same(current.Info, item.Info))
                            {
                                status = CompositeFrameStatus.StaleFrame;
                            }

                            if (status == CompositeFrameStatus.Success && pixels is not null)
                            {
                                root.Cached?.Dispose();
                                root.Cached = pixels;
                                root.CachedInfo = item.Info;
                                pixels = null;
                                Deliver(root, item.Info, status, root.Cached);
                            }
                            else
                            {
                                Deliver(root, item.Info, status, null, item.Waiters);
                            }
                        }
                    }
                    finally { pixels?.Dispose(); item.Cpu?.Dispose(); item.Cpu = null; }
                }
                CompositeFrameInfo info;
                long deadline;
                Dictionary<Reader, long> waiters;
                lock (gate)
                {
                    Expire();
                    var raw = frames.ObserveCompositeMetadata(root.Source);
                    if (raw is not null && raw.Info.Usage is not ("Playing" or "Paused"))
                    {
                        return CompositeFrameStatus.UnsupportedStage;
                    }

                    var current = Current(root);
                    if (current is null)
                    {
                        return CompositeFrameStatus.Unavailable;
                    }

                    info = current.Info;
                    if (root.CachedInfo is not null && !Same(root.CachedInfo, info))
                    {
                        root.Cached?.Dispose();
                        root.Cached = null;
                        root.CachedInfo = null;
                    }
                    var demand = readers.Where(reader => ReferenceEquals(reader.PendingRoot, root)).ToArray();
                    if (demand.Length == 0)
                    {
                        return CompositeFrameStatus.Success;
                    }

                    if (root.Cached is not null)
                    {
                        Deliver(root, info, CompositeFrameStatus.Success, root.Cached);
                        return CompositeFrameStatus.Success;
                    }
                    if (captures.Any(item => ReferenceEquals(item.Root, root)) || root.LastCapture != long.MinValue && now() - root.LastCapture < 100)
                    {
                        return CompositeFrameStatus.Busy;
                    }

                    deadline = demand.Min(reader => reader.RequestedAt) + 1000;
                    root.LastCapture = now();
                    waiters = demand.ToDictionary(reader => reader, reader => reader.Serial);
                }
                var layout = CompositeSnapshotPixels.TryGetLayout(info.Info.Storage.Width, info.Info.Storage.Height, (long)info.Info.Storage.Width * 16, out _, out var length);
                if (layout != CompositeFrameStatus.Success)
                {
                    lock (gate)
                    {
                        Deliver(root, info, layout, null);
                    }

                    return layout;
                }
                if (!CompositeSnapshotBudget.Process.TryReserve((long)length * 2, true, out var native))
                {
                    lock (gate)
                    {
                        Deliver(root, info, CompositeFrameStatus.ResourceLimit, null, waiters);
                    }

                    return CompositeFrameStatus.ResourceLimit;
                }
                IResourceMemoryAllocation? cpu = null;
                ICompositeFrameCapture? capture = null;
                var transferred = false;
                Exception? primary = null;
                try
                {
                    if (!TryReserveCpu(length, out cpu))
                    {
                        lock (gate)
                        {
                            Deliver(root, info, CompositeFrameStatus.ResourceLimit, null, waiters);
                        }

                        return CompositeFrameStatus.ResourceLimit;
                    }
                    transferred = true;
                    var status = createCapture(root.Source, info, context, native!, out capture);
                    if (status == CompositeFrameStatus.Success && capture is null)
                    {
                        throw new InvalidOperationException("Capture success has no owned endpoint.");
                    }

                    if (status == CompositeFrameStatus.Success)
                    {
                        lock (gate)
                        {
                            if (Active(root))
                            {
                                captures.Add(new(root, info, capture!, cpu!, deadline, waiters));
                                SubmittedCaptureCount++;
                                capture = null;
                                cpu = null;
                            }
                        }
                    }
                    else if (status != CompositeFrameStatus.Busy)
                    {
                        lock (gate)
                        {
                            Deliver(root, info, status, null, waiters);
                        }
                    }

                    return status;
                }
                catch (Exception error) { primary = error; throw; }
                finally
                {
                    var cleanup = new List<Exception>();
                    if (!transferred)
                    {
                        try
                        {
                            native!.Dispose();
                        }
                        catch (Exception error) { cleanup.Add(error); Failure(native!, error); }
                    }

                    if (capture is not null)
                    {
                        try
                        {
                            Abandon(capture, CompositeFrameStatus.ProviderStopped);
                        }
                        catch (Exception error) { cleanup.Add(error); }
                    }

                    try
                    {
                        cpu?.Dispose();
                    }
                    catch (Exception error) { cleanup.Add(error); Failure(cpu!, error); }
                    if (cleanup.Count != 0)
                    {
                        if (primary is not null)
                        {
                            cleanup.Insert(0, primary);
                        }

                        throw new AggregateException("Composite capture factory and cleanup failed.", cleanup);
                    }
                }
            }
            catch (Exception error) { Failure(root, error); try { RemoveRoot(root); } catch (Exception cleanup) { throw new AggregateException(error, cleanup); } throw; }
            finally { lock (gate) { root.Pumping = false; } Exit(); QueueWake(root); }
        }
        private void Deliver(Root root, CompositeFrameInfo info, CompositeFrameStatus status, CompositeSnapshotPixels? pixels, Dictionary<Reader, long>? waiters = null)
        {
            foreach (var reader in readers.Where(reader => ReferenceEquals(reader.PendingRoot, root)).ToArray())
            {
                if (waiters is not null && (!waiters.TryGetValue(reader, out var serial) || serial != reader.Serial))
                {
                    continue;
                }

                reader.PendingRoot = null;
                reader.Status = status;
                if (status == CompositeFrameStatus.Success && pixels is not null)
                {
                    var entry = new SnapshotEntry();
                    entry.Snapshot = pixels.CreateSnapshot(info, () => { lock (gate) { if (ReferenceEquals(reader.Held, entry)) { reader.Held = null; } } });
                    reader.Unread?.Snapshot.Dispose();
                    reader.Unread = entry;
                }
            }
        }
        private void Expire()
        {
            // 通常の Update は発行済みフレームを一時的に取り下げる。
            // 同じ登録が閉じるか当初の期限に達するまで、読取り要求は残す。
            foreach (var reader in readers)
            {
                if (reader.PendingRoot is { } root && (!Active(root) || now() - reader.RequestedAt >= 1000))
                {
                    reader.PendingRoot = null;
                    reader.Status = !Active(root) ? CompositeFrameStatus.Unavailable : CompositeFrameStatus.Timeout;
                }
            }
        }
        private void QueueWake(Root root)
        {
            lock (gate)
            {
                if (!Active(root) || root.WakeQueued || root.Waking || (!captures.Any(item => ReferenceEquals(item.Root, root)) && !readers.Any(reader => ReferenceEquals(reader.PendingRoot, root))))
                {
                    return;
                }

                root.WakeQueued = true;
                calls++;
            }
            IDisposable? timer = null;
            Exception? primary = null;
            try
            {
                var delay = root.LastWake == long.MinValue ? 0 : (int)Math.Max(0, 100 - (now() - root.LastWake));
                timer = scheduleWake(() => Wake(root), delay);
                lock (gate)
                {
                    if (Active(root) && root.WakeQueued)
                    {
                        root.Timer = timer;
                        timer = null;
                    }
                }
            }
            catch (Exception error)
            {
                primary = error;
                lock (gate)
                {
                    root.WakeQueued = false;
                }

                Failure(root, error);
                try
                {
                    RemoveRoot(root);
                }
                catch (Exception cleanup) { primary = new AggregateException(error, cleanup); throw primary; }
                throw;
            }
            finally
            {
                Exception? cleanup = null;
                try
                {
                    timer?.Dispose();
                }
                catch (Exception error) { cleanup = error; Failure(timer!, error); }
                finally { Exit(); }
                if (cleanup is not null)
                {
                    throw primary is null ? cleanup : new AggregateException(primary, cleanup);
                }
            }
        }
        private void Wake(Root root)
        {
            IDisposable? timer;
            lock (gate)
            {
                root.WakeQueued = false;
                timer = root.Timer;
                root.Timer = null;
                if (!Active(root))
                {
                    return;
                }

                calls++;
                root.Waking = true;
                root.LastWake = now();
            }
            try
            {
                timer?.Dispose();
                ExpireCaptures(root, false);
                bool demand;
                lock (gate)
                {
                    Expire();
                    demand = Active(root) && (captures.Any(item => ReferenceEquals(item.Root, root)) || readers.Any(reader => ReferenceEquals(reader.PendingRoot, root)));
                }
                if (demand && !root.Draw())
                {
                    RemoveRoot(root);
                }
            }
            catch (Exception error) { Failure(root, error); try { RemoveRoot(root); } catch (Exception cleanup) { Failure(root, cleanup); } }
            finally { lock (gate) { root.Waking = false; } Exit(); try { QueueWake(root); } catch (Exception error) { Failure(root, error); } }
        }
        private void ExpireCaptures(Root root, bool pumpOwns)
        {
            Pending[] expired;
            lock (gate)
            {
                Expire();
                expired = captures.Where(item => ReferenceEquals(item.Root, root) && now() >= item.Deadline && (pumpOwns || !root.Pumping)).ToArray();
                foreach (var item in expired)
                {
                    captures.Remove(item);
                }
            }
            var errors = new List<Exception>();
            foreach (var item in expired)
            {
                try
                {
                    Abandon(item.Capture, CompositeFrameStatus.Timeout);
                }
                catch (Exception error) { errors.Add(error); }
                finally { item.Cpu?.Dispose(); item.Cpu = null; }
            }

            if (errors.Count != 0)
            {
                throw new AggregateException("Expired capture handoff failed.", errors);
            }
        }
        private void Failure(object resource, Exception error)
        {
            lock (gate)
            {
                failures.Add(error);
            }

            lock (retentionGate)
            {
                failed.Add(this);
                failed.Add(resource);
            }
        }
        private void Abandon(ICompositeFrameCapture capture, CompositeFrameStatus reason)
        {
            try
            {
                capture.Abandon(reason);
            }
            catch (Exception error) { Failure(capture, error); throw; }
        }
        private void RemoveRoot(Root root)
        {
            IDisposable? timer;
            CompositeSnapshotPixels? cache;
            lock (gate)
            {
                if (!root.Active)
                {
                    return;
                }

                calls++;
                root.Active = false;
                roots.Remove(root.Source);
                timer = root.Timer;
                root.Timer = null;
                root.WakeQueued = false;
                cache = root.Cached;
                root.Cached = null;
                root.CachedInfo = null;
                foreach (var reader in readers.Where(reader => ReferenceEquals(reader.PendingRoot, root)))
                {
                    reader.PendingRoot = null;
                    reader.Status = CompositeFrameStatus.Unavailable;
                }
                // 実行中の Pump がキャプチャーを所有し、Exit の前に返却または破棄を行う。
            }
            try
            {
                try
                {
                    timer?.Dispose();
                }
                catch (Exception error) { Failure(timer!, error); }
                cache?.Dispose();
                CleanupIdleCaptures(root);
            }
            finally { Exit(); }
        }
        private void CleanupIdleCaptures(Root? root = null)
        {
            Pending[] pending;
            lock (gate)
            {
                pending = captures.Where(item => !item.Root.Pumping && (stopped || !item.Root.Active) && (root is null || ReferenceEquals(root, item.Root))).ToArray();
                foreach (var item in pending)
                {
                    captures.Remove(item);
                }
            }
            var errors = new List<Exception>();
            foreach (var item in pending)
            {
                try
                {
                    Abandon(item.Capture, CompositeFrameStatus.ProviderStopped);
                }
                catch (Exception error) { errors.Add(error); }
                finally { item.Cpu?.Dispose(); item.Cpu = null; }
            }
            if (errors.Count != 0)
            {
                throw new AggregateException("Capture handoff failed.", errors);
            }
        }
        private void Exit()
        {
            try
            {
                CleanupIdleCaptures();
            }
            catch (Exception error) { Failure(this, error); }
            bool close;
            lock (gate)
            {
                calls--;
                close = stopped && calls == 0 && !cleanupStarted;
                if (close)
                {
                    cleanupStarted = true;
                }
            }
            if (close)
            {
                lock (gate)
                {
                    if (failures.Count == 0)
                    {
                        completion.TrySetResult();
                    }
                    else
                    {
                        completion.TrySetException(new AggregateException("Composite provider callback cleanup failed.", failures));
                    }
                }
            }
        }
        public void Dispose()
        {
            Root[] registered;
            lock (gate)
            {
                if (stopped)
                {
                    return;
                }

                stopped = true;
                calls++;
                registered = roots.Values.ToArray();
                foreach (var reader in readers)
                {
                    reader.PendingRoot = null;
                    reader.Status = CompositeFrameStatus.ProviderStopped;
                    reader.Unread?.Snapshot.Dispose();
                    reader.Unread = null;
                }
            }
            var errors = new List<Exception>();
            try
            {
                foreach (var root in registered)
                {
                    try
                    {
                        RemoveRoot(root);
                    }
                    catch (Exception error) { errors.Add(error); }
                }
            }
            finally { Exit(); }
            if (errors.Count != 0)
            {
                throw new AggregateException("Composite provider stop failed.", errors);
            }
        }
        private sealed class Reader(CompositeFrameProvider owner, IDisposable registration) : ICompositeFrameSnapshotReader
        {
            internal bool Disposed; internal Root? PendingRoot; internal long RequestedAt, Serial; internal SnapshotEntry? Unread, Held;
            internal CompositeFrameStatus Status = CompositeFrameStatus.Unavailable;
            public CompositeFrameStatus RequestLatest(HostObjectId source)
            {
                Root root;
                lock (owner.gate)
                {
                    if (Disposed)
                    {
                        return CompositeFrameStatus.Cancelled;
                    }

                    if (owner.stopped)
                    {
                        return CompositeFrameStatus.ProviderStopped;
                    }

                    if (!owner.roots.TryGetValue(source, out root!))
                    {
                        return CompositeFrameStatus.Unavailable;
                    }

                    var current = owner.frames.ObserveCompositeMetadata(source);
                    if (current is null)
                    {
                        return CompositeFrameStatus.Unavailable;
                    }

                    if (current.Info.Usage is not ("Playing" or "Paused"))
                    {
                        return CompositeFrameStatus.UnsupportedStage;
                    }

                    Serial = checked(Serial + 1);
                    PendingRoot = root;
                    RequestedAt = owner.now();
                    Status = CompositeFrameStatus.Busy;
                    Unread?.Snapshot.Dispose();
                    Unread = null;
                }
                owner.QueueWake(root);
                return CompositeFrameStatus.Success;
            }
            public CompositeFrameStatus TryTakeLatest(out CompositeFrameCpuSnapshot? snapshot)
            {
                lock (owner.gate)
                {
                    snapshot = null;
                    if (Disposed)
                    {
                        return CompositeFrameStatus.Cancelled;
                    }

                    if (owner.stopped)
                    {
                        return CompositeFrameStatus.ProviderStopped;
                    }

                    owner.Expire();
                    if (Held is not null)
                    {
                        return CompositeFrameStatus.Busy;
                    }

                    if (Unread is null)
                    {
                        return Status;
                    }

                    Held = Unread;
                    snapshot = Unread.Snapshot;
                    Unread = null;
                    Status = PendingRoot is null ? CompositeFrameStatus.Unavailable : CompositeFrameStatus.Busy;
                    return CompositeFrameStatus.Success;
                }
            }
            public void Cancel()
            {
                lock (owner.gate)
                {
                    PendingRoot = null;
                    Unread?.Snapshot.Dispose();
                    Unread = null;
                    Status = CompositeFrameStatus.Cancelled;
                }
            }
            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (Disposed)
                    {
                        return;
                    }

                    Disposed = true;
                    Cancel();
                    owner.readers.Remove(this);
                    registration.Dispose();
                }
            }
        }
    }
}
