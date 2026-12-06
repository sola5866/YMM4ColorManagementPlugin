// D3D11VA表面からのコピー完了待ちと関連資源を管理する。
using System.Collections.Concurrent;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using AVHWFramesContext = FFmpeg.AutoGen.AVHWFramesContext;
using AVPixelFormat = FFmpeg.AutoGen.AVPixelFormat;
using AVFrame = FFmpeg.AutoGen.AVFrame;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // 発行したコピーが使う可能性のある参照をすべて保持する。
    // 呼び出し側が待機を打ち切った後も、フェンスかイベントクエリでコピー完了を確認するか、
    // D3D11 デバイスの削除が確認できるまで所有者の登録を維持する。
    internal sealed class FfmpegD3D11VaPendingCopy : IDisposable
    {
        private static readonly ConcurrentDictionary<long, FfmpegD3D11VaPendingCopy> Pending = new();
        private static long nextId;
        private static long fenceEventCompletions;
        private static long queryCompletions;
        private static long callerFenceWaitCompletions, backgroundMonitorStarts;
        internal static Action? AfterSourceReturnForTests;
        internal static Action? BeforeDestinationAllocationForTests;

        internal static long FenceEventCompletions => Interlocked.Read(ref fenceEventCompletions);
        internal static long QueryCompletions => Interlocked.Read(ref queryCompletions);
        internal static long CallerFenceWaitCompletions => Interlocked.Read(ref callerFenceWaitCompletions);
        internal static long BackgroundMonitorStarts => Interlocked.Read(ref backgroundMonitorStarts);

        private FfmpegD3D11VaCopyDeviceResources? sharedDevice;
        private readonly object gate = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource cleanupCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly FfmpegD3D11VaSelectedFrame? decoderFrame;
        private readonly ID3D11Texture2D? source;
        private ID3D11Texture2D? destination;
        private InputMemoryShare? destinationMemory;
        private readonly ID3D11Device? device;
        private readonly ID3D11DeviceContext? context;
        private readonly ID3D11Multithread? multithread;
        private readonly ID3D11Query? query;
        private ID3D11DeviceContext4? fenceContext;
        private ID3D11Fence? fence;
        private EventWaitHandle? fenceEvent;
        private readonly int slice;
        private readonly int width;
        private readonly int height;
        private readonly Format inputFormat;
        private readonly H1WaitProbe.WaitTrace? waitTrace;
        private long registryId;
        private bool markerSubmitted;
        private bool fenceEventRegistered;
        private bool completionConfirmed;
        private bool deviceRemoved;
        private bool abandoned;
        private bool released;
        private bool callerOwnsWait, monitorStarted;
        private IDisposable? pendingLifetime;
        internal Action? CallerWaitEnteredForTests
        {
            get; set;
        }

        internal unsafe FfmpegD3D11VaPendingCopy(AVFrame* frame, FfmpegD3D11VaCopyDeviceResourcePool? pool = null,
            IDisposable? pendingLifetime = null)
        {
            this.pendingLifetime = pendingLifetime;
            try
            {
                pool?.TrackCleanup(CleanupCompletion);
                waitTrace = H1WaitProbe.Begin("decoder-copy");
                decoderFrame = new FfmpegD3D11VaSelectedFrame(frame);
                var sliceValue = (nint)frame->data[1];
                if (frame->data[0] is null || sliceValue < 0 || sliceValue > int.MaxValue)
                {
                    throw new NotSupportedException("The D3D11VA decoder surface or slice is unavailable.");
                }

                slice = checked((int)sliceValue);
                width = frame->width;
                height = frame->height;
                source = RetainSource((nint)frame->data[0]);
                var description = source.Description;
                inputFormat = description.Format;
                var framesContext = frame->hw_frames_ctx is null
                    ? null : (AVHWFramesContext*)frame->hw_frames_ctx->data;
                var expectedFormat = framesContext is not null
                    && framesContext->format == AVPixelFormat.AV_PIX_FMT_D3D11
                    ? framesContext->sw_format switch
                    {
                        AVPixelFormat.AV_PIX_FMT_NV12 => Format.NV12,
                        AVPixelFormat.AV_PIX_FMT_P010LE => Format.P010,
                        AVPixelFormat.AV_PIX_FMT_P012LE => Format.P016,
                        AVPixelFormat.AV_PIX_FMT_YUYV422 => Format.YUY2,
                        AVPixelFormat.AV_PIX_FMT_Y210LE => Format.Y210,
                        AVPixelFormat.AV_PIX_FMT_Y212LE => Format.Y216,
                        AVPixelFormat.AV_PIX_FMT_VUYX => Format.AYUV,
                        AVPixelFormat.AV_PIX_FMT_XV30LE => Format.Y410,
                        AVPixelFormat.AV_PIX_FMT_XV36LE => Format.Y416,
                        AVPixelFormat.AV_PIX_FMT_BGRA => Format.B8G8R8A8_UNorm,
                        AVPixelFormat.AV_PIX_FMT_RGBA => Format.R8G8B8A8_UNorm,
                        AVPixelFormat.AV_PIX_FMT_X2BGR10LE => Format.R10G10B10A2_UNorm,
                        _ => Format.Unknown,
                    }
                    : Format.Unknown;
                var requiresEvenWidth = inputFormat is Format.NV12 or Format.P010 or Format.P016
                    or Format.YUY2 or Format.Y210 or Format.Y216;
                var requiresEvenHeight = inputFormat is Format.NV12 or Format.P010 or Format.P016;
                if (inputFormat == Format.Unknown || inputFormat != expectedFormat || description.MipLevels != 1
                    || description.Width < width || description.Height < height
                    || width <= 0 || (requiresEvenWidth && (width & 1) != 0)
                    || height <= 0 || (requiresEvenHeight && (height & 1) != 0)
                    || slice >= description.ArraySize)
                {
                    throw new NotSupportedException("The D3D11VA frame has no matching supported surface and software format.");
                }

                var actualDevice = source.Device; // 保持しているコピー元から、キャッシュ済みラッパーを借りる。
                sharedDevice = pool?.Acquire(actualDevice) ?? new FfmpegD3D11VaCopyDeviceResources(actualDevice);
                device = sharedDevice.Device;
                context = sharedDevice.Context;
                multithread = sharedDevice.Protection;
                var reservation = InputResourceMemory.Reserve(sharedDevice.Capacity, CopiedByteCount, 0, "decoder-mandatory-copy");
                destinationMemory = InputMemoryShare.Own(reservation);
                BeforeDestinationAllocationForTests?.Invoke();
                destination = device.CreateTexture2D(new Texture2DDescription(
                    inputFormat, width, height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource));
                destinationMemory?.Commit();
                query = device.CreateQuery(QueryType.Event);
                TryCreateFenceNotification();
            }
            catch (Exception primary)
            {
                try
                {
                    ReleaseResources();
                }
                catch (Exception cleanup) { throw new FfmpegD3D11VaCopyException("Decoder copy construction could not return its resources.", new AggregateException(primary, cleanup)); }
                throw;
            }
        }

        internal Task Completion => completion.Task;
        internal Task CleanupCompletion => cleanupCompletion.Task;
        internal long CopiedByteCount => CopyByteCount(inputFormat, width, height);
        internal static long CopyByteCount(Format format, int width, int height) => format switch
        {
            Format.NV12 => checked((long)width * height * 3 / 2),
            Format.P010 or Format.P016 => checked((long)width * height * 3),
            Format.YUY2 => checked((long)width * height * 2),
            Format.Y210 or Format.Y216 or Format.AYUV or Format.Y410
                or Format.B8G8R8A8_UNorm or Format.R8G8B8A8_UNorm
                or Format.R10G10B10A2_UNorm => checked((long)width * height * 4),
            Format.Y416 => checked((long)width * height * 8),
            _ => throw new InvalidOperationException("Unsupported D3D11VA surface size."),
        };
        internal bool HasUnconfirmedSubmission
        {
            get
            {
                lock (gate)
                {
                    return registryId != 0 && !completionConfirmed && !deviceRemoved;
                }
            }
        }

        internal void Submit(Action<D3D11VaCopyState>? observeState, bool deferFenceWait = false)
        {
            var guard = multithread!;
            var submissionFailed = false;
            guard.Enter();
            try
            {
                // 最初のコマンドを送る前に登録する。ネイティブ呼び出しが例外を返しても、
                // 既に処理をキューに積んだ可能性があるため再試行しない。
                registryId = Interlocked.Increment(ref nextId);
                Pending.TryAdd(registryId, this);
                VideoInputResourceInventory.PendingGpuCopyStarted();
                observeState?.Invoke(D3D11VaCopyState.SubmissionUnknown);
                context!.CopySubresourceRegion(destination!, 0, 0, 0, 0, source!, slice,
                    new Box(0, 0, 0, width, height, 1));
                if (fence is not null)
                {
                    fenceContext!.Signal(fence, 1);
                }

                context.End(query!);
                context.Flush();
                markerSubmitted = true;
                waitTrace?.Submitted();
                if (fence is not null)
                {
                    try
                    {
                        fence.SetEventOnCompletion(1, fenceEvent!);
                        fenceEventRegistered = true;
                    }
                    catch when (!IsDeviceRemoved())
                    {
                        // フェンスのシグナルの後にイベントクエリを発行する。
                        // OS の通知が使えない場合も、このクエリで完了を確認できる。
                    }
                }
            }
            catch
            {
                // CopySubresourceRegion が処理をキューに積んだ可能性があれば、完了マーカーの追加を試みる。
                // 追加も失敗した場合は、参照を隔離して保持する。
                if (registryId != 0 && !markerSubmitted)
                {
                    try
                    {
                        context!.End(query!);
                        context.Flush();
                        markerSubmitted = true;
                    }
                    catch { }
                }
                submissionFailed = true;
                throw;
            }
            finally
            {
                guard.Leave();
                if (submissionFailed)
                {
                    if (markerSubmitted)
                    {
                        StartMonitor();
                    }
                    else if (registryId != 0)
                    {
                        StartRemovalMonitor();
                    }
                }
            }
            // 復号ワーカーは同期処理で動く。
            // この呼び出し側なら、非同期の中継を作らずフェンスのイベントを直接待てる。
            lock (gate)
            {
                if (deferFenceWait && fenceEventRegistered && !abandoned
                    && FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests is null)
                {
                    return;
                }
            }
            StartMonitor();
        }

        internal void WaitForCompletion(TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }

            var watch = Stopwatch.StartNew();
            var ownsWait = false;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(released || abandoned, this);
                if (!markerSubmitted)
                {
                    throw new InvalidOperationException("The decoder copy has no submitted marker.");
                }

                if (!completionConfirmed && !deviceRemoved && !monitorStarted && !callerOwnsWait
                    && fenceEventRegistered && FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests is null)
                {
                    ownsWait = callerOwnsWait = true;
                }
            }
            if (ownsWait)
            {
                try
                {
                    CallerWaitEnteredForTests?.Invoke();
                    if (WaitForFenceOnCaller(timeout, watch))
                    {
                        return;
                    }
                }
                finally
                {
                    bool startBackground;
                    lock (gate)
                    {
                        callerOwnsWait = false;
                        startBackground = ClaimBackgroundMonitor();
                    }
                    if (startBackground)
                    {
                        QueueMonitor();
                    }
                }
            }
            else
            {
                StartMonitor();
            }
            // 試験用の観測、通知非対応、またはバックグラウンドでの待機開始済みの場合は、
            // 従来どおり期限と失敗条件を備えた Task 経路を使う。
            var remaining = timeout - watch.Elapsed;
            completion.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)
                .GetAwaiter().GetResult();
        }

        private bool WaitForFenceOnCaller(TimeSpan timeout, Stopwatch watch)
        {
            while (true)
            {
                if (FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests is not null)
                {
                    return false;
                }

                var remaining = timeout - watch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("The D3D11VA copy completion deadline expired.");
                }
                // callerOwnsWait が有効な間は、バックグラウンド側がイベントを待たない。
                // Dispose は待機の打ち切りを記録できるが、待機中のイベントは解放しない。
                var signaled = fenceEvent!.WaitOne(remaining < TimeSpan.FromMilliseconds(100)
                    ? remaining : TimeSpan.FromMilliseconds(100));
                lock (gate)
                {
                    if (FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests is not null)
                    {
                        return false;
                    }

                    var value = fence!.CompletedValue;
                    if (value == ulong.MaxValue || IsDeviceRemoved())
                    {
                        waitTrace?.Emit("device-removed");
                        Complete(removed: true);
                        throw new IOException("The D3D11VA decoder device was removed.");
                    }
                    if (value >= 1)
                    {
                        waitTrace?.Emit("complete");
                        Complete(removed: false);
                        Interlocked.Increment(ref callerFenceWaitCompletions);
                        if (signaled)
                        {
                            Interlocked.Increment(ref fenceEventCompletions);
                        }
                        else
                        {
                            Interlocked.Increment(ref queryCompletions);
                        }

                        return true;
                    }
                }
            }
        }

        internal ID3D11Device RetainProducerDevice()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(released || abandoned, this);
                return device!.QueryInterface<ID3D11Device>();
            }
        }

        internal bool TryBorrowOnQueue(ID3D11Device consumer, nint immediateContextIdentity,
            out IDecodedGpuInput? input)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(released || abandoned, this);
                input = null;
                if (!markerSubmitted || deviceRemoved || device!.NativePointer != consumer.NativePointer
                    || context!.NativePointer != immediateContextIdentity)
                {
                    return false;
                }

                var alias = destination!.QueryInterface<ID3D11Texture2D>();
                try
                {
                    input = new FfmpegOwnedGpuInput(alias, width, height, destinationMemory?.Share());
                }
                catch { alias.Dispose(); throw; }
                return true;
            }
        }

        internal IDecodedGpuInput TakeCompletedTexture()
        {
            lock (gate)
            {
                if (!completionConfirmed || abandoned || released || destination is null)
                {
                    throw new InvalidOperationException("The D3D11VA copy has no transferable completed texture.");
                }

                var input = new FfmpegOwnedGpuInput(destination, width, height, destinationMemory);
                destination = null;
                destinationMemory = null;
                try
                {
                    ReleaseResources();
                }
                catch (Exception primary) { try { input.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
                return input;
            }
        }

        public void Dispose()
        {
            var startBackground = false;
            lock (gate)
            {
                if (released)
                {
                    return;
                }

                if (registryId != 0 && !completionConfirmed && !deviceRemoved)
                {
                    abandoned = true;
                    startBackground = ClaimBackgroundMonitor();
                }
                else
                {
                    ReleaseResources();
                }
            }
            if (startBackground)
            {
                QueueMonitor();
            }
        }

        // 所有者の切り替えはすべて gate 内で行う。待機を開始する前に予約することで、
        // 呼び出し側、Dispose、タイムアウト後の引き継ぎが重複して待機を始めるのを防ぐ。
        private bool ClaimBackgroundMonitor()
        {
            if (released || completionConfirmed || deviceRemoved || !markerSubmitted
                || callerOwnsWait || monitorStarted)
            {
                return false;
            }

            monitorStarted = true;
            return true;
        }
        private void StartMonitor()
        {
            bool start;
            lock (gate)
            {
                start = ClaimBackgroundMonitor();
            }

            if (start)
            {
                QueueMonitor();
            }
        }
        private void QueueMonitor()
        {
            Interlocked.Increment(ref backgroundMonitorStarts);
            _ = Task.Run(PollCompletionAsync);
        }

        private void StartRemovalMonitor() => _ = Task.Run(async () =>
        {
            // 有効なマーカーがないため完了を判定できない。
            // デバイスの削除が確認できるまで、デコーダーのフレームと両方のテクスチャを保持する。
            while (!IsDeviceRemoved())
            {
                await Task.Delay(100).ConfigureAwait(false);
            }

            waitTrace?.Emit("device-removed");
            Complete(removed: true);
        });

        private async Task PollCompletionAsync()
        {
            lock (gate)
            {
                if (released || completionConfirmed || deviceRemoved)
                {
                    return;
                }
            }

            if (fenceEventRegistered)
            {
                await PollFenceCompletionAsync().ConfigureAwait(false);
                return;
            }
            while (true)
            {
                try
                {
                    var probe = FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests;
                    var suppressed = probe?.Invoke() == false;
                    if (!suppressed)
                    {
                        var guard = multithread!;
                        var ready = false;
                        guard.Enter();
                        try
                        {
                            var pollStart = Stopwatch.GetTimestamp();
                            ready = context!.GetData(query!, AsyncGetDataFlags.DoNotFlush, out int result)
                                && result != 0;
                            waitTrace?.Polled(pollStart, Stopwatch.GetTimestamp(), ready);
                        }
                        finally { guard.Leave(); }
                        if (ready)
                        {
                            waitTrace?.Emit("complete");
                            Complete(removed: false);
                            Interlocked.Increment(ref queryCompletions);
                            return;
                        }
                    }
                    if (IsDeviceRemoved())
                    {
                        waitTrace?.Emit("device-removed");
                        Complete(removed: true);
                        return;
                    }
                }
                catch (Exception error)
                {
                    if (IsDeviceRemoved())
                    {
                        waitTrace?.Emit("device-removed");
                        Complete(removed: true);
                        return;
                    }
                    // GetData の失敗では、処理完了もデバイス削除も確定しない。
                    // 要求側を起こした後も、全参照を保持して状態の確認を続ける。
                    completion.TrySetException(error);
                }
                var delayStart = Stopwatch.GetTimestamp();
                await Task.Delay(2).ConfigureAwait(false);
                waitTrace?.Slept(delayStart, Stopwatch.GetTimestamp());
            }
        }

        private async Task PollFenceCompletionAsync()
        {
            while (true)
            {
                try
                {
                    var probe = FfmpegD3D11VaSurfaceCopier.CompletionProbeForTests;
                    if (probe?.Invoke() == false)
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        continue;
                    }
                    var eventSignaled = await WaitForFenceEventAsync().ConfigureAwait(false);
                    var completedValue = fence!.CompletedValue;
                    if (completedValue == ulong.MaxValue || IsDeviceRemoved())
                    {
                        waitTrace?.Emit("device-removed");
                        Complete(removed: true);
                        return;
                    }
                    if (eventSignaled && completedValue >= 1)
                    {
                        waitTrace?.Emit("complete");
                        Complete(removed: false);
                        Interlocked.Increment(ref fenceEventCompletions);
                        return;
                    }
                    if (!eventSignaled && completedValue >= 1)
                    {
                        // OS の通知が欠けた場合は、
                        // フェンス本体を確認して処理完了を判定する。
                        waitTrace?.Emit("complete");
                        Complete(removed: false);
                        Interlocked.Increment(ref queryCompletions);
                        return;
                    }
                    if (IsDeviceRemoved())
                    {
                        waitTrace?.Emit("device-removed");
                        Complete(removed: true);
                        return;
                    }
                }
                catch (Exception error)
                {
                    if (IsDeviceRemoved())
                    {
                        waitTrace?.Emit("device-removed");
                        Complete(removed: true);
                        return;
                    }
                    completion.TrySetException(error);
                }
            }
        }

        private async Task<bool> WaitForFenceEventAsync()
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

        private void TryCreateFenceNotification()
        {
            try
            {
                if (sharedDevice!.FenceDevice is null || sharedDevice.FenceContext is null)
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

        private void Complete(bool removed)
        {
            lock (gate)
            {
                if (released)
                {
                    return;
                }

                if (removed)
                {
                    deviceRemoved = true;
                    completion.TrySetException(new IOException("The D3D11VA decoder device was removed."));
                }
                else
                {
                    completionConfirmed = true;
                    completion.TrySetResult();
                }
                if (abandoned || removed)
                {
                    ReleaseResources();
                }
            }
        }

        private bool IsDeviceRemoved()
        {
            try
            {
                return device!.DeviceRemovedReason.Failure;
            }
            catch { return false; }
        }

        private unsafe void ReleaseResources()
        {
            if (released)
            {
                return;
            }

            released = true;
            List<Exception>? errors = null;
            void Free(IDisposable? value)
            {
                try
                {
                    value?.Dispose();
                }
                catch (Exception e) { (errors ??= []).Add(e); }
            }
            Free(fenceEvent);
            Free(fence);
            Free(query);
            var beforeDestination = errors?.Count ?? 0;
            Free(destination);
            if ((errors?.Count ?? 0) > beforeDestination)
            {
                destinationMemory?.Isolate();
                if (destination is { NativePointer: not 0 })
                {
                    NativeResourceIsolation.Retain([destination]);
                }
            }
            Free(destinationMemory);
            destinationMemory = null;
            var beforeSource = errors?.Count ?? 0;
            Free(source);
            if ((errors?.Count ?? 0) > beforeSource && decoderFrame is not null)
            {
                try
                {
                    FfmpegD3D11VaFramePoolMemory.NativeReturnFailed(decoderFrame.Frame);
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }

            try
            {
                AfterSourceReturnForTests?.Invoke();
            }
            catch (Exception error) { (errors ??= []).Add(error); }
            Free(decoderFrame);
            Free(Interlocked.Exchange(ref pendingLifetime, null));
            try
            {
                sharedDevice?.Release();
            }
            catch (Exception e) { (errors ??= []).Add(e); }
            sharedDevice = null;
            if (registryId != 0)
            {
                Pending.TryRemove(registryId, out _);
                VideoInputResourceInventory.PendingGpuCopyStopped();
            }
            if (deviceRemoved)
            {
                (errors ??= []).Add(new IOException("The decoder device was removed before copy retirement."));
            }

            if (errors is not null)
            {
                var error = new AggregateException("Pending decoder copy cleanup failed.", errors);
                cleanupCompletion.TrySetException(error);
                throw error;
            }
            cleanupCompletion.TrySetResult();
        }

        private static ID3D11Texture2D RetainSource(nint pointer)
        {
            Marshal.AddRef(pointer);
            try
            {
                return new ID3D11Texture2D(pointer);
            }
            catch
            {
                Marshal.Release(pointer);
                throw;
            }
        }

    }
}
