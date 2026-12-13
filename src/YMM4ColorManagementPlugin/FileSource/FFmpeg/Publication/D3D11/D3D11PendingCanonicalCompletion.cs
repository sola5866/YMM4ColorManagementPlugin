// GPUへ投入したCanonical変換の完了待ちと結果の所有権を管理する。
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission
{
    // 呼び出しが失敗またはタイムアウトすると、GPU が使用中でも呼び出し側は借用を返せる。
    // GPU の完了またはデバイスの削除を確認するまで、別の COM 参照を保持する。
    internal sealed partial class D3D11PendingCanonicalCompletion : IDisposable
    {
        private static readonly TimeSpan FastFencePollWindow = TimeSpan.FromMilliseconds(8);
        private static readonly ConcurrentDictionary<long, D3D11PendingCanonicalCompletion> Pending = new();
        private static long nextId;
        private static long fenceCompletions;
        private static long queryCompletions;

        private static long deviceResourceSetsCreated, deviceResourceReuses;
        internal static long DeviceResourceSetsCreated => Interlocked.Read(ref deviceResourceSetsCreated);
        internal static long DeviceResourceReuses => Interlocked.Read(ref deviceResourceReuses);
        private readonly DeviceResources sharedDevice;
        private readonly object gate = new();
        private readonly List<nint> retainedPointers = [];
        private readonly List<InputMemoryShare> retainedMemory = [];
        private readonly List<IDisposable> retainedOwners = [];
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Completion => completion.Task;
        internal bool CompletedSuccessfully => Volatile.Read(ref completionConfirmed) && Completion.IsCompletedSuccessfully;
        internal bool IsUsableOnConsumer => !Completion.IsCompleted || CompletedSuccessfully;
        private IQueuedDecodedGpuInput? inputCopy;
        private nint inputCopyTexture;

        internal void RetainInputCopy(IQueuedDecodedGpuInput input, ID3D11Texture2D texture)
        {
            var retained = input.RetainForCompletion();
            if (retained is null)
            {
                return;
            }

            try
            {
                RetainOwner(retained);
            }
            catch
            {
                retained.Dispose();
                throw;
            }
            inputCopyTexture = texture.NativePointer;
            inputCopy = retained;
        }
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
        private readonly ID3D11Query? query;
        private readonly GpuWaitProbe.WaitTrace? waitTrace = GpuWaitProbe.Begin("canonical-conversion");
        private long registryId;
        private bool markerSubmitted;
        private bool completionConfirmed;
        private bool abandoned;
        private bool retired;
        internal ulong FenceValue { get; private set; }
        internal Action? BeforeSignalForTests
        {
            get; set;
        }

        internal static int PendingCount => Pending.Count;
        internal static long FenceCompletions => Interlocked.Read(ref fenceCompletions);
        internal static long QueryCompletions => Interlocked.Read(ref queryCompletions);

        internal D3D11PendingCanonicalCompletion(ID3D11Device device, params ID3D11DeviceChild[] resources)
            : this(device, null, resources) { }

        internal D3D11PendingCanonicalCompletion(DeviceResources owner, params ID3D11DeviceChild[] resources)
            : this(owner.Device, owner, resources) { }

        private D3D11PendingCanonicalCompletion(ID3D11Device device, DeviceResources? owner, ID3D11DeviceChild[] resources)
        {
            sharedDevice = owner?.Acquire() ?? DeviceResources.Rent(device);
            this.device = sharedDevice.Device;
            context = sharedDevice.Context;
            multithread = sharedDevice.Protection;
            try
            {
                // 空きがなければコマンドを記録する前に失敗し、入力経路で代替を選べる。
                sharedDevice.ReserveCompletion();
                try
                {
                    if (!sharedDevice.SupportsFence)
                    {
                        query = this.device.CreateQuery(QueryType.Event);
                    }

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
                }
                catch
                {
                    try
                    {
                        ReleasePointers();
                    }
                    finally
                    {
                        try { query?.Dispose(); }
                        finally { sharedDevice.ReturnCompletion(); }
                    }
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
            multithread.Enter();
            try
            {
                SubmitMarkerUnderProtection();
            }
            finally { multithread.Leave(); }
        }

        internal void SubmitMarkerUnderProtection()
        {
            BeforeSignalForTests?.Invoke();
            if (sharedDevice.SupportsFence)
            {
                FenceValue = sharedDevice.Signal();
            }
            else
            {
                context.End(query!);
            }

            context.Flush();
            markerSubmitted = true;
            waitTrace?.Submitted();
        }

        internal ulong GetSubmittedValue(DeviceResources producer) =>
            ReferenceEquals(producer, sharedDevice) && markerSubmitted ? FenceValue : 0;

        internal void Wait(TimeSpan timeout, Exception? injectedFailure)
        {
            if (injectedFailure is not null)
            {
                throw injectedFailure;
            }

            var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
            var waitStart = Stopwatch.GetTimestamp();
            var spin = new SpinWait();
            while (Environment.TickCount64 < deadline)
            {
                var pollStart = waitTrace is null ? 0 : Stopwatch.GetTimestamp();
                var value = sharedDevice.CompletedValue;
                if (value == ulong.MaxValue || sharedDevice.IsDeviceRemoved())
                {
                    throw new IOException("The D3D11 conversion device was removed.");
                }

                var ready = MarkerCompleted(value);
                waitTrace?.Polled(pollStart, Stopwatch.GetTimestamp(), ready);
                if (ready)
                {
                    ConfirmCompletion();
                    if (sharedDevice.SupportsFence)
                    {
                        Interlocked.Increment(ref fenceCompletions);
                    }
                    else
                    {
                        Interlocked.Increment(ref queryCompletions);
                    }

                    waitTrace?.Emit("complete");
                    return;
                }

                var pauseStart = waitTrace is null ? 0 : Stopwatch.GetTimestamp();
                PauseBeforeCompletionPoll(ref spin, waitStart, sharedDevice.SupportsFence);
                waitTrace?.Slept(pauseStart, Stopwatch.GetTimestamp());
            }

            waitTrace?.Emit("timeout");
            throw new TimeoutException("The D3D11 source RGB conversion did not complete in time.");
        }

        internal static void PauseBeforeCompletionPoll(ref SpinWait spin, long waitStart, bool usesFence)
        {
            // Windows の Sleep(1) はタイマー分解能によって約 16 ms 待つことがある。
            // フェンスは短時間だけ実行権を譲りながら確認し、長引く待機とクエリはスリープする。
            if (usesFence && Stopwatch.GetElapsedTime(waitStart) < FastFencePollWindow)
            {
                spin.SpinOnce(sleep1Threshold: -1);
            }
            else
            {
                Thread.Sleep(1);
            }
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
                        SubmitMarker();
                    }
                    catch
                    {
                        // マーカーを発行できなければ、デバイス削除の確認まで資源を保持する。
                    }
                }

                sharedDevice.TrackRetirement(TryCollectRetirement);
            }
        }

        internal bool TryCollectRetirement()
        {
            lock (gate)
            {
                if (retired || !abandoned)
                {
                    return retired;
                }

                try
                {
                    var value = sharedDevice.CompletedValue;
                    if (value == ulong.MaxValue || sharedDevice.IsDeviceRemoved())
                    {
                        Retire();
                        return true;
                    }

                    if (!MarkerCompleted(value))
                    {
                        return false;
                    }

                    Exception? failure = null;
                    try
                    {
                        ConfirmCompletion();
                    }
                    catch (Exception error)
                    {
                        failure = error;
                    }
                    Retire(failure);
                    return true;
                }
                catch
                {
                    // 観測の失敗だけでは資源を返せない。解放処理の例外は Completion で通知済み。
                    return retired;
                }
            }
        }

        private void ConfirmCompletion()
        {
            inputCopy?.ConfirmCopyCompletionAfterConversion(new(sharedDevice, FenceValue, inputCopyTexture));
            Volatile.Write(ref completionConfirmed, true);
        }

        private bool MarkerCompleted(ulong completedValue)
        {
            if (!markerSubmitted)
            {
                return false;
            }

            if (sharedDevice.SupportsFence)
            {
                return completedValue >= FenceValue;
            }

            multithread.Enter();
            try
            {
                return context.GetData(query!, AsyncGetDataFlags.DoNotFlush, out int complete)
                    && complete != 0 && !sharedDevice.IsDeviceRemoved();
            }
            finally { multithread.Leave(); }
        }

        private void Retire(Exception? predecessorFailure = null)
        {
            lock (gate)
            {
                if (retired)
                {
                    return;
                }

                retired = true;
                List<Exception>? errors = predecessorFailure is null ? null : [predecessorFailure];
                void Free(Action release)
                {
                    try
                    {
                        release();
                    }
                    catch (Exception e) { (errors ??= []).Add(e); }
                }
                Free(() => query?.Dispose());
                Free(ReleasePointers);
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

                Free(sharedDevice.ReturnCompletion);
                Free(sharedDevice.Release);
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
    }
}
