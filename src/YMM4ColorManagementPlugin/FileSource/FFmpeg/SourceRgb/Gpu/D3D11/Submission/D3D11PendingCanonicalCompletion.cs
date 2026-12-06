// GPUへ投入したCanonical変換の完了待ちと結果の所有権を管理する。
using System.Collections.Concurrent;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission
{
    // 呼び出しが失敗またはタイムアウトすると、GPU が使用中でも呼び出し側は借用を返せる。
    // GPU の完了またはデバイスの削除を確認するまで、別の COM 参照を保持する。
    internal sealed class D3D11PendingCanonicalCompletion : IDisposable
    {
        private static readonly ConcurrentDictionary<long, D3D11PendingCanonicalCompletion> Pending = new();
        private static long nextId;
        private static long fenceEventCompletions;
        private static long queryCompletions;

        private static long deviceResourceSetsCreated, deviceResourceReuses;
        internal static long DeviceResourceSetsCreated => Interlocked.Read(ref deviceResourceSetsCreated);
        internal static long DeviceResourceReuses => Interlocked.Read(ref deviceResourceReuses);
        private readonly DeviceResources sharedDevice;
        private readonly object gate = new();
        private readonly List<nint> retainedPointers = new();
        private readonly List<InputMemoryShare> retainedMemory = [];
        private readonly List<IDisposable> retainedOwners = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => completion.Task;
        internal void RetainOwner(IDisposable owner)
        {
            ArgumentNullException.ThrowIfNull(owner);
            if (registryId != 0 || retired)
            {
                throw new InvalidOperationException("conversion-owner-must-precede-submission");
            }

            retainedOwners.Add(owner);
        }
        internal void RetainMemory(IEnumerable<InputMemoryShare?> claims)
        {
            if (registryId != 0 || retired)
            {
                throw new InvalidOperationException("conversion-memory-must-precede-submission");
            }

            foreach (var claim in claims)
            {
                if (claim is null)
                {
                    continue;
                }

                var shared = claim.Share();
                try
                {
                    retainedMemory.Add(shared);
                }
                catch { shared.Dispose(); throw; }
            }
        }
        private readonly ID3D11Device device;
        private readonly ID3D11DeviceContext context;
        private readonly ID3D11Multithread multithread;
        private readonly ID3D11Query query;
        private readonly H1WaitProbe.WaitTrace? waitTrace = H1WaitProbe.Begin("canonical-conversion");
        private ID3D11DeviceContext4? fenceContext;
        private ID3D11Fence? fence;
        private EventWaitHandle? fenceEvent;
        private long registryId;
        private bool markerSubmitted;
        private bool eventRegistered;
        private bool completionConfirmed;
        private bool abandoned;
        private bool retired;

        internal static int PendingCount => Pending.Count;
        internal static long FenceEventCompletions => Interlocked.Read(ref fenceEventCompletions);
        internal static long QueryCompletions => Interlocked.Read(ref queryCompletions);

        internal D3D11PendingCanonicalCompletion(ID3D11Device device, params ID3D11DeviceChild[] resources)
            : this(device, null, resources) { }

        internal D3D11PendingCanonicalCompletion(DeviceResources owner, params ID3D11DeviceChild[] resources)
            : this(owner.Device, owner, resources) { }

        private D3D11PendingCanonicalCompletion(ID3D11Device device, DeviceResources? owner, ID3D11DeviceChild[] resources)
        {
            sharedDevice = owner?.Acquire(device) ?? new DeviceResources(device);
            this.device = sharedDevice.Device;
            context = sharedDevice.Context;
            multithread = sharedDevice.Protection;
            try
            {
                query = device.CreateQuery(QueryType.Event);
                try
                {
                    foreach (var resource in resources)
                    {
                        var pointer = resource.NativePointer;
                        retainedPointers.Add(pointer);
                        try
                        {
                            Marshal.AddRef(pointer);
                        }
                        catch { retainedPointers.RemoveAt(retainedPointers.Count - 1); throw; }
                    }
                    TryCreateFence();
                }
                catch
                {
                    try
                    {
                        fenceEvent?.Dispose();
                    }
                    finally { try { fence?.Dispose(); } finally { try { ReleasePointers(); } finally { query.Dispose(); } } }
                    throw;
                }
            }
            catch { sharedDevice.Release(); throw; }
        }

        internal void Begin()
        {
            registryId = Interlocked.Increment(ref nextId);
            Pending.TryAdd(registryId, this);
        }

        internal void SubmitMarker()
        {
            if (fence is not null)
            {
                fenceContext!.Signal(fence, 1);
            }

            context.End(query);
            context.Flush();
            markerSubmitted = true;
            waitTrace?.Submitted();
            if (fence is null)
            {
                return;
            }

            try
            {
                fence.SetEventOnCompletion(1, fenceEvent!);
                eventRegistered = true;
            }
            catch when (!IsDeviceRemoved())
            {
                // クエリはシグナルの後に発行しているため、有効な完了マーカーとして使える。
            }
        }

        internal void Wait(TimeSpan timeout, Exception? injectedFailure)
        {
            if (injectedFailure is not null)
            {
                throw injectedFailure;
            }

            var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
            while (Environment.TickCount64 < deadline)
            {
                if (IsDeviceRemoved() || fence?.CompletedValue == ulong.MaxValue)
                {
                    throw new IOException("The D3D11 conversion device was removed.");
                }

                if (eventRegistered)
                {
                    var remaining = Math.Max(0, deadline - Environment.TickCount64);
                    if (fenceEvent!.WaitOne((int)Math.Min(remaining, 100)))
                    {
                        var completed = fence!.CompletedValue;
                        if (completed == ulong.MaxValue || IsDeviceRemoved())
                        {
                            throw new IOException("The D3D11 conversion device was removed.");
                        }

                        if (completed >= 1)
                        {
                            completionConfirmed = true;
                            Interlocked.Increment(ref fenceEventCompletions);
                            waitTrace?.Emit("complete");
                            return;
                        }
                    }
                }
                else
                {
                    if (QueryCompleted() && !IsDeviceRemoved())
                    {
                        completionConfirmed = true;
                        Interlocked.Increment(ref queryCompletions);
                        waitTrace?.Emit("complete");
                        return;
                    }
                    Thread.Sleep(1);
                }
            }
            throw new TimeoutException("The H1 D3D11 conversion did not complete in time.");
        }

        internal void Abandon()
        {
            lock (gate)
            {
                if (retired || registryId == 0 || abandoned)
                {
                    return;
                }

                abandoned = true;
                if (!markerSubmitted)
                {
                    try
                    {
                        context.End(query);
                        context.Flush();
                        markerSubmitted = true;
                    }
                    catch { /* マーカーがなければ、デバイス削除を確認したときだけ資源を解放できる。 */ }
                }
            }
            _ = Task.Run(MonitorAsync);
        }

        private async Task MonitorAsync()
        {
            while (true)
            {
                try
                {
                    if (IsDeviceRemoved() || fence?.CompletedValue == ulong.MaxValue)
                    {
                        Retire();
                        return;
                    }
                    if (markerSubmitted)
                    {
                        if (eventRegistered)
                        {
                            await WaitForEventAsync().ConfigureAwait(false);
                            var completed = fence!.CompletedValue;
                            if (completed == ulong.MaxValue || IsDeviceRemoved())
                            {
                                Retire();
                                return;
                            }
                            if (completed >= 1)
                            {
                                Retire();
                                return;
                            }
                        }
                        else if (QueryCompleted())
                        {
                            Retire();
                            return;
                        }
                    }
                }
                catch
                {
                    // 観測に失敗しても、GPU の処理が終わったとは判断できない。
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        private async Task<bool> WaitForEventAsync()
        {
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(fenceEvent!,
                static (state, timedOut) =>
                    ((TaskCompletionSource<bool>)state!).TrySetResult(!timedOut),
                signal, 100, executeOnlyOnce: true);
            try
            {
                return await signal.Task.ConfigureAwait(false);
            }
            finally { registration.Unregister(null); }
        }

        private bool QueryCompleted()
        {
            multithread.Enter();
            try
            {
                return context.GetData(query, AsyncGetDataFlags.DoNotFlush, out int complete)
                    && complete != 0;
            }
            finally { multithread.Leave(); }
        }

        private bool IsDeviceRemoved()
        {
            try
            {
                return device.DeviceRemovedReason.Failure;
            }
            catch { return false; }
        }

        private void TryCreateFence()
        {
            try
            {
                if (sharedDevice.FenceDevice is null || sharedDevice.FenceContext is null)
                {
                    return;
                }

                fenceContext = sharedDevice.FenceContext;
                fence = sharedDevice.FenceDevice.CreateFence(0, FenceFlags.Shared);
                fenceEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !IsDeviceRemoved())
            {
                fenceEvent?.Dispose();
                fence?.Dispose();
                fenceEvent = null;
                fence = null;
                fenceContext = null;
            }
        }

        private void Retire()
        {
            lock (gate)
            {
                if (retired)
                {
                    return;
                }

                retired = true;
                List<Exception>? errors = null;
                void Free(Action release)
                {
                    try
                    {
                        release();
                    }
                    catch (Exception e) { (errors ??= []).Add(e); }
                }
                Free(() => fenceEvent?.Dispose());
                Free(() => fence?.Dispose());
                Free(query.Dispose);
                Free(ReleasePointers);
                Free(sharedDevice.Release);
                foreach (var owner in retainedOwners)
                {
                    Free(owner.Dispose);
                }

                retainedOwners.Clear();
                if (errors is not null)
                {
                    foreach (var claim in retainedMemory)
                    {
                        Free(claim.Isolate);
                    }
                }

                foreach (var claim in retainedMemory)
                {
                    Free(claim.Dispose);
                }

                retainedMemory.Clear();
                if (registryId != 0)
                {
                    Pending.TryRemove(registryId, out _);
                }

                if (errors is not null)
                {
                    var failure = new AggregateException("Pending conversion cleanup failed.", errors);
                    completion.TrySetException(failure);
                    throw failure;
                }
                completion.TrySetResult();
            }
        }

        private void ReleasePointers()
        {
            foreach (var pointer in retainedPointers)
            {
                Marshal.Release(pointer);
            }

            retainedPointers.Clear();
        }

        public void Dispose()
        {
            bool needsMonitor;
            lock (gate)
            {
                if (retired || abandoned)
                {
                    return;
                }

                needsMonitor = registryId != 0 && !completionConfirmed;
            }
            if (needsMonitor)
            {
                Abandon();
                return;
            }
            Retire();
        }

        // この段の所有者と処理中のコマンドが、それぞれ一つの参照を保持する。
        // 所有者の終了後も、処理中のコマンドが使うハンドルは有効。
        internal sealed class DeviceResources : IDisposable
        {
            private readonly object gate = new();
            private int references = 1;
            private bool closed;
            internal ID3D11Device Device { get; private set; } = null!;
            internal ID3D11DeviceContext Context { get; private set; } = null!;
            internal ID3D11Multithread Protection { get; private set; } = null!;
            internal ID3D11Device5? FenceDevice
            {
                get; private set;
            }
            internal ID3D11DeviceContext4? FenceContext
            {
                get; private set;
            }
            internal bool Released
            {
                get
                {
                    lock (gate)
                    {
                        return references == 0;
                    }
                }
            }
            internal DeviceResources(ID3D11Device device)
            {
                try
                {
                    Device = device.QueryInterface<ID3D11Device>();
                    Context = Device.ImmediateContext.QueryInterface<ID3D11DeviceContext>();
                    Protection = Context.QueryInterface<ID3D11Multithread>();
                    try
                    {
                        FenceDevice = Device.QueryInterface<ID3D11Device5>();
                        FenceContext = Context.QueryInterface<ID3D11DeviceContext4>();
                    }
                    catch (Exception error) when (error is not OutOfMemoryException && !Device.DeviceRemovedReason.Failure)
                    {
                        FenceContext?.Dispose();
                        FenceContext = null;
                        FenceDevice?.Dispose();
                        FenceDevice = null;
                    }
                    Interlocked.Increment(ref deviceResourceSetsCreated);
                }
                catch (Exception original)
                {
                    try
                    {
                        Release();
                    }
                    catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                    throw;
                }
            }
            internal DeviceResources Acquire(ID3D11Device expected)
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(closed || references == 0, this);
                    if (expected.NativePointer == 0 || expected.NativePointer != Device.NativePointer)
                    {
                        throw new InvalidOperationException("GPU completion device changed.");
                    }

                    checked
                    {
                        references++;
                    }
                    Interlocked.Increment(ref deviceResourceReuses);
                    return this;
                }
            }
            internal void Release()
            {
                lock (gate)
                {
                    if (references <= 0)
                    {
                        throw new InvalidOperationException("GPU completion handle reference underflow.");
                    }

                    if (--references != 0)
                    {
                        return;
                    }
                }
                List<Exception>? errors = null;
                void Free(IDisposable? value)
                {
                    try
                    {
                        value?.Dispose();
                    }
                    catch (Exception e) { (errors ??= []).Add(e); }
                }
                Free(FenceContext);
                Free(FenceDevice);
                Free(Protection);
                Free(Context);
                Free(Device);
                if (errors is not null)
                {
                    throw new AggregateException("GPU completion device cleanup failed.", errors);
                }
            }
            public void Dispose()
            {
                lock (gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    closed = true;
                }
                Release();
            }
        }
    }
}
