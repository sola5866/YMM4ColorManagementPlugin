using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Retirement;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Integration.Composition.Graphics
{
    /// <summary>中核がネイティブコンテキストの対応を管理します。識別子の発行と GPU 処理は描画層が行います。
    /// 使用終了時は、パイプラインから対象コンテキストの不変なスタンプを受け取ります。
    /// フレームとネイティブコールバックが両方とも正常に終了するまで、コンテキスト参照を有効に保ちます。</summary>
    internal sealed class NativeGraphicsContextRouter : IFrameUpdateRetirementFactory, IFrameDrawRetirementFactory
    {
        private static readonly object retentionGate = new();
        private static readonly HashSet<NativeGraphicsContextRouter> retained = [];
        private static readonly Dictionary<long, ResourceMemoryBudget.State> adapterStates = [];
        private readonly Dictionary<long, ResourceMemoryBudget.Gpu> adapterBudgets = [];
        private ICpuResourceMemoryBudget? cpuMemory;
        internal void ConfigureCpuMemory(ICpuResourceMemoryBudget budget)
        {
            lock (gate)
            {
                if (contexts.Count != 0 || cpuMemory is not null)
                {
                    throw new InvalidOperationException("resource-budget-configuration-late");
                }

                cpuMemory = budget;
            }
        }
        internal IGpuResourceMemoryBudget? GetAdapterMemory(long luid)
        {
            lock (gate)
            {
                return adapterBudgets.GetValueOrDefault(luid);
            }
        }
        private IGpuResourceMemoryBudget? MemoryFor(ID2D1DeviceContext context)
        {
            if (cpuMemory is null)
            {
                return null;
            }

            return AdmitAdapterMemory(DirectXAdapterMemoryObservation.FromContext(context));
        }
        internal IGpuResourceMemoryBudget? AdmitAdapterMemory(IResourceMemoryObservation observation)
        {
            ArgumentNullException.ThrowIfNull(observation);
            if (cpuMemory is null)
            {
                observation.Dispose();
                return null;
            }
            var ownsObservation = true;
            ResourceMemoryBudget.Gpu? created = null;
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    if (adapterBudgets.TryGetValue(observation.AdapterLuid, out var existing))
                    {
                        ownsObservation = false;
                        observation.Dispose();
                        return existing;
                    }
                    ResourceMemoryBudget.State state;
                    lock (retentionGate)
                    {
                        if (!adapterStates.TryGetValue(observation.AdapterLuid, out state!))
                        {
                            adapterStates.Add(observation.AdapterLuid, state = new());
                        }
                    }
                    created = new ResourceMemoryBudget.Gpu(state, observation.AdapterLuid, cpuMemory, observation.Read, observation.Dispose, observation.SystemMemory);
                    ownsObservation = false;
                    adapterBudgets.Add(observation.AdapterLuid, created);
                    return created;
                }
            }
            catch (Exception primary)
            {
                try
                {
                    if (created is not null)
                    {
                        created.Dispose();
                    }
                    else if (ownsObservation)
                    {
                        observation.Dispose();
                    }
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
        }
        private readonly object gate = new();
        private readonly Dictionary<nint, Route> contexts = [];
        private readonly Dictionary<ExecutionContextStamp, Route> stamps = [];
        private readonly Dictionary<HostObjectId, Root> roots = [];
        private readonly HashSet<Route> retiringRoutes = [];
        internal event Action<ExecutionContextStamp>? InputContextRetiring;
        private sealed class Root
        {
            internal readonly HashSet<Route> Routes = [];
            internal readonly List<Task> Proofs = [];
            internal readonly TaskCompletionSource Drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Calls;
            internal bool Closing;
            internal Task? Closure;
        }
        internal IDisposable EnterRoot(HostObjectId root)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (!roots.TryGetValue(root, out var use))
                {
                    roots.Add(root, use = new());
                }

                ObjectDisposedException.ThrowIf(use.Closing, this);
                use.Calls++;
                return new RootCall(this, use);
            }
        }
        private sealed class RootCall(NativeGraphicsContextRouter owner, Root root) : IDisposable
        {
            private int returned;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref returned, 1) != 0)
                {
                    return;
                }

                lock (owner.gate)
                {
                    root.Calls--;
                    if (root.Closing && root.Calls == 0)
                    {
                        root.Drain.TrySetResult();
                    }
                }
            }
        }
        internal Route Observe(HostObjectId root, ID2D1DeviceContext borrowed)
        {
            Root use;
            lock (gate)
            {
                if (!roots.TryGetValue(root, out use!) || use.Calls == 0)
                {
                    throw new InvalidOperationException("Native context observation requires its root callback.");
                }
            }
            return ObserveCore(borrowed, false, use);
        }
        internal Task CloseRootAfter(HostObjectId root, Task successfulSourceAndNativeClosure)
        {
            lock (gate)
            {
                if (!roots.TryGetValue(root, out var use))
                {
                    return Task.CompletedTask;
                }

                if (use.Closing)
                {
                    return use.Closure!;
                }

                use.Closing = true;
                if (use.Calls == 0)
                {
                    use.Drain.TrySetResult();
                }

                return use.Closure = ReleaseRootAsync(root, use, successfulSourceAndNativeClosure);
            }
        }
        internal void TrackRoot(HostObjectId root, Task proof)
        {
            lock (gate)
            {
                if (!roots.TryGetValue(root, out var use))
                {
                    throw new InvalidOperationException("Native root cleanup lost its ownership registration.");
                }

                use.Proofs.RemoveAll(value => value.IsCompletedSuccessfully);
                use.Proofs.Add(proof);
            }
        }
        private async Task ReleaseRootAsync(HostObjectId root, Root use, Task proof)
        {
            lock (retentionGate)
            {
                retained.Add(this);
            }

            await Task.WhenAll(proof, use.Drain.Task).ConfigureAwait(false);
            Task[] cleanups;
            lock (gate)
            {
                cleanups = use.Proofs.ToArray();
            }

            await Task.WhenAll(cleanups).ConfigureAwait(false);
            List<Task> pending = [];
            lock (gate)
            {
                foreach (var route in use.Routes)
                {
                    route.Roots--;
                    if (route.Roots != 0 || route.Pinned)
                    {
                        continue;
                    }

                    contexts.Remove((nint)route.Identity.Stamp.ContextId);
                    stamps.Remove(route.Identity.Stamp);
                    retiringRoutes.Add(route);
                    route.Retiring = true;
                    if (route.Calls == 0)
                    {
                        route.Drain.TrySetResult();
                    }

                    pending.Add(route.Closure = ReleaseRouteAsync(route));
                }
            }
            await Task.WhenAll(pending).ConfigureAwait(false);
            lock (gate)
            {
                roots.Remove(root);
                if (!closing && retiringRoutes.Count == 0 && !roots.Values.Any(value => value.Closing))
                {
                    lock (retentionGate)
                    {
                        retained.Remove(this);
                    }
                }
            }
        }
        private async Task ReleaseRouteAsync(Route route)
        {
            // 呼び出し元がルーターのロック中に終了処理を始める場合がある。
            // そのロックの外で所有者に通知してから、個別に発行した識別子を無効にする。
            await Task.Yield();
            await route.Drain.Task.ConfigureAwait(false);
            var errors = new List<Exception>();
            try
            {
                InputContextRetiring?.Invoke(route.Identity.Stamp);
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                await route.Identity.Retire().ConfigureAwait(false);
                route.Context.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                throw new AggregateException("native-input-context-retirement-failed", errors);
            }

            lock (gate)
            {
                retiringRoutes.Remove(route);
            }
        }
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource cpuDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        private bool closing, closeStarted, proofAccepted, released;
        private readonly Action<Route>? afterAcquire;
        internal NativeGraphicsContextRouter(Action<Route>? afterAcquire = null)
        {
            this.afterAcquire = afterAcquire;
        }
        internal Task Completion => completion.Task;
        internal int CallsForTests
        {
            get
            {
                lock (gate)
                {
                    return calls;
                }
            }
        }
        internal sealed class Route
        {
            internal int Roots, Calls;
            internal bool Pinned, Retiring;
            internal Task? Closure;
            internal readonly TaskCompletionSource Drain = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal DirectXFrameIdentityOwner Identity
            {
                get;
            }
            internal ID2D1DeviceContext Context
            {
                get;
            }
            internal Route(ID2D1DeviceContext borrowed, IGpuResourceMemoryBudget? budget = null)
            {
                Identity = new(borrowed, budget);
                ID2D1DeviceContext? ownedContext = null;
                try
                {
                    Context = ownedContext = Identity.RetainContext(borrowed);
                }
                catch (Exception error)
                {
                    var failures = new List<Exception> { error };
                    try
                    {
                        ownedContext?.Dispose();
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                    try
                    {
                        Identity.Dispose();
                    }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                    if (failures.Count > 1)
                    {
                        lock (retentionGate)
                        {
                            failedAcquisitions.Add(this);
                        }

                        throw new AggregateException(failures);
                    }
                    throw;
                }
            }
        }
        private static readonly HashSet<Route> failedAcquisitions = [];
        internal Route Observe(ID2D1DeviceContext borrowed)
            => ObserveCore(borrowed, true);
        private Route ObserveCore(ID2D1DeviceContext borrowed, bool pin, Root? use = null)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            var pointer = borrowed.NativePointer;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                if (pointer == 0)
                {
                    throw new ObjectDisposedException(nameof(borrowed));
                }

                if (contexts.TryGetValue(pointer, out var known))
                {
                    if (!known.Identity.IsCurrent(borrowed))
                    {
                        throw new InvalidOperationException("Native context changed before retirement.");
                    }

                    known.Pinned |= pin;
                    if (use is not null && use.Routes.Add(known))
                    {
                        known.Roots++;
                    }

                    return known;
                }
                calls++;
            }
            Route? acquired = null;
            try
            {
                acquired = new Route(borrowed, MemoryFor(borrowed));
                afterAcquire?.Invoke(acquired);
                Route result;
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closing, this);
                    if (borrowed.NativePointer != pointer || acquired.Context.NativePointer != pointer ||
                        acquired.Identity.Stamp.ContextId != pointer.ToInt64() || !acquired.Identity.IsCurrent(borrowed))
                    {
                        throw new InvalidOperationException("Borrowed native context changed during independent acquisition.");
                    }

                    if (contexts.TryGetValue(pointer, out var existing))
                    {
                        result = existing;
                    }
                    else
                    {
                        contexts.Add(pointer, acquired);
                        stamps.Add(acquired.Identity.Stamp, acquired);
                        result = acquired;
                        acquired = null;
                    }
                    result.Pinned |= pin;
                    if (use is not null && use.Routes.Add(result))
                    {
                        result.Roots++;
                    }
                }
                var unused = acquired;
                acquired = null;
                ReturnUnregistered(unused);
                return result;
            }
            catch (Exception error)
            {
                try
                {
                    ReturnUnregistered(acquired);
                }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
            finally { Exit(); }
        }
        private static void ReturnUnregistered(Route? route)
        {
            if (route is null)
            {
                return;
            }

            var errors = new List<Exception>();
            try
            {
                route.Context.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            try
            {
                route.Identity.Dispose();
            }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0)
            {
                lock (retentionGate)
                {
                    failedAcquisitions.Add(route);
                }

                throw new AggregateException(errors);
            }
        }
        private Route Enter(ExecutionContextStamp exact)
        {
            lock (gate)
            {
                if (proofAccepted || released || !stamps.TryGetValue(exact, out var route))
                {
                    throw new InvalidOperationException("No issued Host route for this execution context.");
                }

                if (!route.Identity.IsCurrent(route.Context))
                {
                    throw new InvalidOperationException("Issued Host native context closed.");
                }

                calls++;
                route.Calls++;
                return route;
            }
        }
        internal bool TryObserveIssued(ExecutionContextStamp exact, out Route? route)
        {
            lock (gate)
            {
                route = null;
                if (closing || released || !stamps.TryGetValue(exact, out var issued) || !issued.Identity.IsCurrent(issued.Context))
                {
                    return false;
                }

                route = issued;
                return true;
            }
        }
        internal bool TryBorrowIssued(ExecutionContextStamp exact, out Route? route, out IDisposable? use)
        {
            lock (gate)
            {
                use = null;
                if (!TryObserveIssued(exact, out route))
                {
                    return false;
                }

                calls++;
                route!.Calls++;
                use = new RouteCall(this, route);
                return true;
            }
        }
        private sealed class RouteCall(NativeGraphicsContextRouter owner, Route route) : IDisposable
        {
            private int returned;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref returned, 1) == 0)
                {
                    owner.Exit(route);
                }
            }
        }
        private void Exit()
        {
            lock (gate)
            {
                calls--;
                if (proofAccepted && calls == 0)
                {
                    cpuDrain.TrySetResult();
                }
            }
        }
        private void Exit(Route route)
        {
            lock (gate)
            {
                route.Calls--;
                if (route.Retiring && route.Calls == 0)
                {
                    route.Drain.TrySetResult();
                }
            }
            Exit();
        }
        IFrameUpdateRetirement IFrameUpdateRetirementFactory.Create(FrameUpdateBatch borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            var route = Enter(borrowed.Context);
            try
            {
                return new DirectXFrameUpdateRetirementFactory(route.Identity, route.Context).Create(borrowed);
            }
            finally { Exit(route); }
        }
        IFrameDrawRetirement IFrameDrawRetirementFactory.Create(FrameDrawBatch borrowed)
        {
            ArgumentNullException.ThrowIfNull(borrowed);
            var route = Enter(borrowed.Context);
            try
            {
                return new DirectXFrameDrawRetirementFactory(route.Identity, route.Context).Create(borrowed);
            }
            finally { Exit(route); }
        }
        internal Task CloseAfter(Task successfulFrameAndNativeClosure)
        {
            ArgumentNullException.ThrowIfNull(successfulFrameAndNativeClosure);
            lock (gate)
            {
                if (closeStarted)
                {
                    return Completion;
                }

                closeStarted = true;
                closing = true;
            }
            lock (retentionGate)
            {
                retained.Add(this);
            }

            _ = ReleaseAfterAsync(successfulFrameAndNativeClosure);
            return Completion;
        }
        internal void StopAdmission()
        {
            lock (gate)
            {
                closing = true;
            }
        }
        private async Task ReleaseAfterAsync(Task proof)
        {
            try
            {
                await proof.ConfigureAwait(false);
            }
            catch (Exception failure) { completion.TrySetException(failure); return; }
            lock (gate)
            {
                proofAccepted = true;
                if (calls == 0)
                {
                    cpuDrain.TrySetResult();
                }
            }
            await cpuDrain.Task.ConfigureAwait(false);
            Task[] pending;
            lock (gate)
            {
                released = true;
                var snapshot = contexts.Values.Concat(retiringRoutes).Distinct().ToArray();
                pending = snapshot.Select(route =>
                {
                    if (route.Closure is not null)
                    {
                        return route.Closure;
                    }

                    route.Retiring = true;
                    if (route.Calls == 0)
                    {
                        route.Drain.TrySetResult();
                    }

                    retiringRoutes.Add(route);
                    return route.Closure = ReleaseRouteAsync(route);
                }).ToArray();
            }
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception failure) { completion.TrySetException(failure); return; }
            lock (gate)
            {
                contexts.Clear();
                stamps.Clear();
                foreach (var budget in adapterBudgets.Values)
                {
                    budget.Dispose();
                }

                adapterBudgets.Clear();
            }
            lock (retentionGate)
            {
                retained.Remove(this);
            }

            completion.TrySetResult();
        }
    }
}
