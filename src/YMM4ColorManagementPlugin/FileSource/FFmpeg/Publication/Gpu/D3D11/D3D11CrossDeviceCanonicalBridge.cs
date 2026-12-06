// 異なるD3D11デバイス間でCanonicalテクスチャーを受け渡す。
using System.Collections.Concurrent;
using System.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal readonly record struct G4TransferTiming(
        double ProducerGpuCopyMilliseconds,
        double ConsumerGpuCopyMilliseconds,
        double ProducerLockWaitMilliseconds,
        double ConsumerLockWaitMilliseconds,
        double CpuSynchronizationRegistrationMilliseconds,
        double CpuCommandSubmissionMilliseconds,
        double CpuCompletionWaitMilliseconds);

    // デバイス間の転送だけを所有する。公開するテクスチャは描画デバイスのプールが所有し、
    // 生成側の完了、グラフの切り離し、借用の返却がそろうまで保持する。
    internal sealed class D3D11CrossDeviceCanonicalBridge : IDisposable
    {
        private static readonly ConcurrentDictionary<long, D3D11CrossDeviceCanonicalBridge> Pending = new();
        private static long nextPendingId;
        private static long fenceEventCompletions;
        private static long queryCompletions;
        private static readonly Guid UnknownId = new("00000000-0000-0000-C000-000000000046");
        private readonly object gate = new();
        private readonly ID3D11Device producerDevice;
        private readonly ID3D11Device consumerDevice;
        private readonly ID3D11DeviceContext4 producerContext;
        private readonly ID3D11DeviceContext4 consumerContext;
        private readonly ID3D11Multithread producerLock;
        private readonly ID3D11Multithread consumerLock;
        private readonly ID3D11Texture2D sharedTexture;
        private readonly ID3D11Texture2D openedTexture;
        private readonly ID3D11UnorderedAccessView? sharedOutputView;
        private readonly ID3D11Fence producerFence;
        private readonly ID3D11Fence consumerFence;
        private readonly Format format;
        private readonly int width;
        private readonly int height;
        private readonly long adapterLuid;
        private readonly long drawDeviceGeneration;
        private ulong nextFenceValue;
        private ulong pendingProducerValue;
        private ID3D11Query? pendingQuery;
        private ID3D11Fence? completionFence;
        private EventWaitHandle? completionEvent;
        private nint retainedSource;
        private InputMemoryShare? retainedSourceMemory;
        private nint retainedTarget;
        private long pendingId;
        private bool producerSignalQueued;
        private bool consumerCommandsQueued;
        private bool completionMarkerQueued;
        private bool completionEventRegistered;
        private bool deferDisposal;
        private bool stopped;
        private bool disposed;
        private InputMemoryShare? memory;

        internal enum SharedOutputPreparationStage
        {
            CreateTexture, OpenTexture, CreateOutputView
        }

        internal sealed class SharedOutputUnsupportedException(
            SharedOutputPreparationStage stage, Exception error)
            : NotSupportedException($"Shader-writable shared FP32 output is unsupported at {stage}.", error)
        {
            internal SharedOutputPreparationStage Stage { get; } = stage;
        }

        internal D3D11CrossDeviceCanonicalBridge(
            ID3D11Device producer, ID3D11Device consumer, int width, int height,
            long drawDeviceGeneration, Format format = Format.R32G32B32A32_Float, InputMemoryHost? memoryHost = null, bool shaderWritable = false,
            Action<SharedOutputPreparationStage>? beforeSharedOutputPreparationForTests = null)
        {
            if (format != Format.R32G32B32A32_Float)
            {
                throw new ArgumentOutOfRangeException(nameof(format));
            }

            this.format = format;
            ArgumentNullException.ThrowIfNull(producer);
            ArgumentNullException.ThrowIfNull(consumer);
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            if (drawDeviceGeneration <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(drawDeviceGeneration));
            }

            var producerLuid = GetAdapterLuid(producer);
            var consumerLuid = GetAdapterLuid(consumer);
            if (producerLuid != consumerLuid || SameComObject(producer.NativePointer, consumer.NativePointer))
            {
                throw new NotSupportedException("G4 requires distinct D3D11 devices on one adapter.");
            }

            this.width = width;
            this.height = height;
            adapterLuid = producerLuid;
            this.drawDeviceGeneration = drawDeviceGeneration;

            ID3D11Device? ownedProducer = null;
            ID3D11Device? ownedConsumer = null;
            ID3D11DeviceContext4? ownedProducerContext = null;
            ID3D11DeviceContext4? ownedConsumerContext = null;
            ID3D11Multithread? ownedProducerLock = null;
            ID3D11Multithread? ownedConsumerLock = null;
            ID3D11Texture2D? ownedShared = null;
            ID3D11Texture2D? ownedOpened = null;
            ID3D11UnorderedAccessView? ownedOutputView = null;
            ID3D11Fence? ownedProducerFence = null;
            ID3D11Fence? ownedConsumerFence = null;
            try
            {
                memory = InputMemoryShare.Own(InputResourceMemory.Reserve(memoryHost is null ? null : InputResourceMemory.For(producer, host: memoryHost),
                    checked((long)width * height * 16), 0, "video-cross-device-shared-surface"));
                ownedProducer = RetainDevice(producer);
                ownedConsumer = RetainDevice(consumer);
                ownedProducerContext = RetainContext4(producer);
                ownedConsumerContext = RetainContext4(consumer);
                ownedProducerLock = ownedProducerContext.QueryInterface<ID3D11Multithread>();
                ownedConsumerLock = ownedConsumerContext.QueryInterface<ID3D11Multithread>();
                ownedProducerLock.SetMultithreadProtected(true);
                ownedConsumerLock.SetMultithreadProtected(true);
                var description = new Texture2DDescription(
                    format, width, height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget | (shaderWritable ? BindFlags.UnorderedAccess : BindFlags.None),
                    miscFlags: ResourceOptionFlags.Shared);
                ownedShared = PrepareSharedOutput(SharedOutputPreparationStage.CreateTexture,
                    () => producer.CreateTexture2D(description));
                memory?.Commit();
                using (var dxgiResource = ownedShared.QueryInterface<IDXGIResource>())
                {
                    ownedOpened = PrepareSharedOutput(SharedOutputPreparationStage.OpenTexture,
                        () => consumer.OpenSharedResource<ID3D11Texture2D>(dxgiResource.SharedHandle));
                }

                if (shaderWritable)
                {
                    ownedOutputView = PrepareSharedOutput(SharedOutputPreparationStage.CreateOutputView,
                        () => producer.CreateUnorderedAccessView(ownedShared));
                }

                using var producer5 = producer.QueryInterface<ID3D11Device5>();
                using var consumer5 = consumer.QueryInterface<ID3D11Device5>();
                ownedProducerFence = producer5.CreateFence(0, FenceFlags.Shared);
                using (var handle = new SafeFileHandle(
                    ownedProducerFence.CreateSharedHandle(null, string.Empty), ownsHandle: true))
                {
                    ownedConsumerFence = consumer5.OpenSharedFence(handle.DangerousGetHandle());
                }

                producerDevice = ownedProducer;
                consumerDevice = ownedConsumer;
                producerContext = ownedProducerContext;
                consumerContext = ownedConsumerContext;
                producerLock = ownedProducerLock;
                consumerLock = ownedConsumerLock;
                sharedTexture = ownedShared;
                openedTexture = ownedOpened;
                sharedOutputView = ownedOutputView;
                producerFence = ownedProducerFence;
                consumerFence = ownedConsumerFence;
            }
            catch
            {
                ownedConsumerFence?.Dispose();
                ownedProducerFence?.Dispose();
                ownedOutputView?.Dispose();
                ownedOpened?.Dispose();
                ownedShared?.Dispose();
                ownedConsumerLock?.Dispose();
                ownedProducerLock?.Dispose();
                ownedConsumerContext?.Dispose();
                ownedProducerContext?.Dispose();
                ownedConsumer?.Dispose();
                ownedProducer?.Dispose();
                memory?.Dispose();
                memory = null;
                throw;
            }

            T PrepareSharedOutput<T>(SharedOutputPreparationStage stage, Func<T> prepare)
            {
                if (!shaderWritable)
                {
                    return prepare();
                }

                try
                {
                    beforeSharedOutputPreparationForTests?.Invoke(stage);
                    return prepare();
                }
                catch (Exception error) when (error.HResult is
                    unchecked((int)0x887A0004)    // DXGI_ERROR_UNSUPPORTED
                    or unchecked((int)0x80070032) // HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED)
                    or unchecked((int)0x80004001)) // E_NOTIMPL
                {
                    CheckDeviceAvailability(producer);
                    CheckDeviceAvailability(consumer);
                    throw new SharedOutputUnsupportedException(stage, error);
                }
            }
        }

        private static void CheckDeviceAvailability(ID3D11Device device)
        {
            var reason = device.DeviceRemovedReason;
            if (reason.Failure)
            {
                // GetDeviceRemovedReason がデバイス削除の理由として INVALID_CALL を返す場合がある。
                throw new COMException($"D3D11 device removed during shared output preparation (0x{reason.Code:X8}).",
                    unchecked((int)0x887A0005)); // DXGI_ERROR_DEVICE_REMOVED
            }
        }

        internal bool IsStopped => stopped;
        // 変換と同期公開が終わるまで、経路側がこの借用を所有する。
        internal (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) ShaderOutput
            => sharedOutputView is { } view ? (sharedTexture, memory, view) : default;
        internal static int PendingCount => Pending.Count;
        internal static long FenceEventCompletions => Interlocked.Read(ref fenceEventCompletions);
        internal static long QueryCompletions => Interlocked.Read(ref queryCompletions);
        internal Action? AfterProducerSubmissionForTests
        {
            get; set;
        }
        internal Action<ID3D11DeviceContext4, ID3D11Fence, ulong>? ConsumerFenceWaitForTests
        {
            get; set;
        }
        internal bool CaptureGpuTimingForTests
        {
            get; set;
        }
        internal G4TransferTiming? LastTiming
        {
            get; private set;
        }
        internal int LastProducerCopies
        {
            get; private set;
        }
        internal int LastConsumerCopies
        {
            get; private set;
        }

        internal SourceRgbPublicationCandidate CopyToPublication(
            ID3D11Texture2D source,
            D3D11SameDeviceTexturePool drawPool,
            string providerId,
            string selectionReason,
            TimeSpan timeout,
            CancellationToken cancellationToken = default, InputMemoryShare? sourceMemory = null)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(drawPool);
            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }

            lock (gate)
            {
                LastTiming = null;
                LastProducerCopies = LastConsumerCopies = 0;
                ObjectDisposedException.ThrowIf(disposed, this);
                if (stopped)
                {
                    throw new InvalidOperationException("G4 device generation is stopped after uncertain GPU work.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (drawPool.AdapterLuid != adapterLuid
                    || drawPool.DeviceGeneration != drawDeviceGeneration)
                {
                    throw new NotSupportedException("G4 draw pool adapter or device generation changed.");
                }

                ValidateTexture(source, producerDevice);
                var alreadyShared = sharedOutputView is not null && source.NativePointer == sharedTexture.NativePointer;
                using var gpuTimer = CaptureGpuTimingForTests
                    ? new G4GpuCopyTimer(producerDevice, consumerDevice) : null;
                var target = drawPool.Acquire(width, height, format);
                var submitted = false;
                var completionConfirmed = false;
                try
                {
                    ValidateTexture(target.Texture, consumerDevice);
                    cancellationToken.ThrowIfCancellationRequested();
                    PreparePending(source, target.Texture, sourceMemory);
                    var producerLockStart = Stopwatch.GetTimestamp();
                    producerLock.Enter();
                    var producerLockEnd = Stopwatch.GetTimestamp();
                    long producerCopyRecorded;
                    long producerSignalRegistered;
                    long producerSubmitEnd;
                    try
                    {
                        gpuTimer?.BeginProducer(producerContext);
                        submitted = true;
                        pendingId = Interlocked.Increment(ref nextPendingId);
                        Pending.TryAdd(pendingId, this);
                        if (!alreadyShared)
                        {
                            producerContext.CopyResource(sharedTexture, source);
                            LastProducerCopies++;
                        }
                        gpuTimer?.EndProducer(producerContext);
                        producerCopyRecorded = Stopwatch.GetTimestamp();
                        producerContext.Signal(producerFence, ++nextFenceValue);
                        pendingProducerValue = nextFenceValue;
                        producerSignalQueued = true;
                        producerSignalRegistered = Stopwatch.GetTimestamp();
                        producerContext.Flush();
                        producerSubmitEnd = Stopwatch.GetTimestamp();
                        AfterProducerSubmissionForTests?.Invoke();
                    }
                    finally { producerLock.Leave(); }

                    var consumerLockStart = Stopwatch.GetTimestamp();
                    consumerLock.Enter();
                    var consumerLockEnd = Stopwatch.GetTimestamp();
                    var consumerLockHeld = true;
                    try
                    {
                        consumerCommandsQueued = true;
                        if (ConsumerFenceWaitForTests is { } waitForTests)
                        {
                            waitForTests(consumerContext, consumerFence, nextFenceValue);
                        }
                        else
                        {
                            consumerContext.Wait(consumerFence, nextFenceValue);
                        }

                        var consumerWaitRegistered = Stopwatch.GetTimestamp();
                        gpuTimer?.BeginConsumer(consumerContext);
                        consumerContext.CopyResource(target.Texture, openedTexture);
                        LastConsumerCopies++;
                        gpuTimer?.EndConsumer(consumerContext);
                        var consumerCopyRecorded = Stopwatch.GetTimestamp();
                        SubmitCompletionMarker();
                        var consumerSubmitEnd = Stopwatch.GetTimestamp();
                        var waitTrace = H1WaitProbe.Begin("publication-copy");
                        waitTrace?.Submitted();
                        // イベント待機中は、受け手のイミディエイトコンテキストに触れない。
                        // ブリッジのロックと保持したテクスチャが、この転送を引き続き保護する。
                        if (completionEventRegistered)
                        {
                            consumerLock.Leave();
                            consumerLockHeld = false;
                        }
                        WaitForCompletion(timeout, cancellationToken, waitTrace);
                        completionConfirmed = true;
                        var completionEnd = Stopwatch.GetTimestamp();
                        if (gpuTimer is not null && !consumerLockHeld)
                        {
                            consumerLock.Enter();
                            consumerLockHeld = true;
                        }
                        var gpuCopy = gpuTimer?.TryCollect(producerContext, consumerContext);
                        if (gpuCopy is not null)
                        {
                            LastTiming = new(
                                gpuCopy.Value.ProducerMilliseconds,
                                gpuCopy.Value.ConsumerMilliseconds,
                                ElapsedMilliseconds(producerLockStart, producerLockEnd),
                                ElapsedMilliseconds(consumerLockStart, consumerLockEnd),
                                ElapsedMilliseconds(producerCopyRecorded, producerSignalRegistered)
                                    + ElapsedMilliseconds(consumerLockEnd, consumerWaitRegistered),
                                ElapsedMilliseconds(producerLockEnd, producerCopyRecorded)
                                    + ElapsedMilliseconds(producerSignalRegistered, producerSubmitEnd)
                                    + ElapsedMilliseconds(consumerWaitRegistered, consumerCopyRecorded)
                                    + ElapsedMilliseconds(consumerCopyRecorded, consumerSubmitEnd),
                                ElapsedMilliseconds(consumerSubmitEnd, completionEnd));
                        }

                        ReleasePending();
                        return target.Complete(providerId, selectionReason);
                    }
                    finally
                    {
                        if (consumerLockHeld)
                        {
                            consumerLock.Leave();
                        }
                    }
                }
                catch
                {
                    if (submitted)
                    {
                        stopped = true;
                        if (completionConfirmed)
                        {
                            ReleasePending();
                        }
                        else
                        {
                            ArmRetirement();
                        }

                        target.Quarantine();
                    }
                    else
                    {
                        ReleasePending();
                        target.Dispose();
                    }
                    throw;
                }
                finally { target.Dispose(); }
            }
        }

        private void PreparePending(ID3D11Texture2D source, ID3D11Texture2D target, InputMemoryShare? sourceMemory)
        {
            pendingQuery = consumerDevice.CreateQuery(QueryType.Event);
            try
            {
                retainedSourceMemory = sourceMemory?.Share();
                Marshal.AddRef(source.NativePointer);
                retainedSource = source.NativePointer;
                Marshal.AddRef(target.NativePointer);
                retainedTarget = target.NativePointer;
                try
                {
                    using var device5 = consumerDevice.QueryInterface<ID3D11Device5>();
                    completionFence = device5.CreateFence(0, FenceFlags.Shared);
                    completionEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                }
                catch (Exception error) when (error is not OutOfMemoryException && !IsConsumerRemoved())
                {
                    completionEvent?.Dispose();
                    completionFence?.Dispose();
                    completionEvent = null;
                    completionFence = null;
                }
            }
            catch
            {
                ReleasePending();
                throw;
            }
        }

        private void SubmitCompletionMarker()
        {
            if (completionFence is not null)
            {
                consumerContext.Signal(completionFence, 1);
            }

            consumerContext.End(pendingQuery!);
            consumerContext.Flush();
            completionMarkerQueued = true;
            if (completionFence is null)
            {
                return;
            }

            try
            {
                completionFence.SetEventOnCompletion(1, completionEvent!);
                completionEventRegistered = true;
            }
            catch when (!IsConsumerRemoved())
            {
                // イベントクエリは受け手側のコピーの後に発行済みで、完了判定に引き続き使える。
            }
        }

        private void WaitForCompletion(TimeSpan timeout, CancellationToken cancellationToken,
            H1WaitProbe.WaitTrace? waitTrace)
        {
            var deadline = Environment.TickCount64 + checked((long)timeout.TotalMilliseconds);
            while (Environment.TickCount64 < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsProducerRemoved() || IsConsumerRemoved()
                    || producerFence.CompletedValue == ulong.MaxValue
                    || completionFence?.CompletedValue == ulong.MaxValue)
                {
                    throw new IOException("A G4 D3D11 device was removed during publication.");
                }

                if (completionEventRegistered)
                {
                    var remaining = Math.Max(0, deadline - Environment.TickCount64);
                    if (completionEvent!.WaitOne((int)Math.Min(remaining, 100)))
                    {
                        var completed = completionFence!.CompletedValue;
                        var producerCompleted = producerFence.CompletedValue;
                        if (completed == ulong.MaxValue || producerCompleted == ulong.MaxValue
                            || IsProducerRemoved() || IsConsumerRemoved())
                        {
                            throw new IOException("A G4 D3D11 device was removed during publication.");
                        }

                        if (producerSignalQueued && producerCompleted >= pendingProducerValue
                            && completed >= 1)
                        {
                            waitTrace?.Emit("complete");
                            Interlocked.Increment(ref fenceEventCompletions);
                            return;
                        }
                    }
                }
                else
                {
                    var pollStart = Stopwatch.GetTimestamp();
                    var ready = consumerContext.GetData(pendingQuery!,
                        AsyncGetDataFlags.DoNotFlush, out int result) && result != 0;
                    waitTrace?.Polled(pollStart, Stopwatch.GetTimestamp(), ready);
                    var producerCompleted = producerFence.CompletedValue;
                    if (producerCompleted == ulong.MaxValue || IsProducerRemoved() || IsConsumerRemoved())
                    {
                        throw new IOException("A G4 D3D11 device was removed during publication.");
                    }

                    if (producerSignalQueued
                        && producerCompleted >= pendingProducerValue
                        && ready && !IsConsumerRemoved())
                    {
                        waitTrace?.Emit("complete");
                        Interlocked.Increment(ref queryCompletions);
                        return;
                    }
                    var sleepStart = Stopwatch.GetTimestamp();
                    Thread.Sleep(1);
                    waitTrace?.Slept(sleepStart, Stopwatch.GetTimestamp());
                }
            }
            waitTrace?.Emit("timeout");
            throw new TimeoutException("G4 consumer copy completion is unknown.");
        }

        private void ArmRetirement()
        {
            if (consumerCommandsQueued && !completionMarkerQueued)
            {
                try
                {
                    consumerLock.Enter();
                    try
                    {
                        consumerContext.End(pendingQuery!);
                        consumerContext.Flush();
                        completionMarkerQueued = true;
                    }
                    finally { consumerLock.Leave(); }
                }
                catch { /* マーカーがなければ、デバイス削除を確認したときだけ資源を解放できる。 */ }
            }
            deferDisposal = true;
            _ = Task.Run(MonitorRetirementAsync);
        }

        private async Task MonitorRetirementAsync()
        {
            while (true)
            {
                try
                {
                    var producerDone = IsProducerRemoved()
                        || producerFence.CompletedValue == ulong.MaxValue
                        || (producerSignalQueued && producerFence.CompletedValue >= pendingProducerValue);
                    var consumerDone = !consumerCommandsQueued || IsConsumerRemoved()
                        || completionFence?.CompletedValue == ulong.MaxValue;
                    if (!consumerDone && completionMarkerQueued)
                    {
                        if (completionEventRegistered)
                        {
                            await WaitForCompletionEventAsync().ConfigureAwait(false);
                            var value = completionFence!.CompletedValue;
                            consumerDone = value == ulong.MaxValue || value >= 1 || IsConsumerRemoved();
                        }
                        else
                        {
                            consumerLock.Enter();
                            try
                            {
                                consumerDone = consumerContext.GetData(pendingQuery!,
                                    AsyncGetDataFlags.DoNotFlush, out int result) && result != 0;
                            }
                            finally { consumerLock.Leave(); }
                        }
                    }
                    if (producerDone && consumerDone)
                    {
                        lock (gate)
                        {
                            if (disposed)
                            {
                                return;
                            }

                            deferDisposal = false;
                            disposed = true;
                            ReleasePending();
                            DisposeCore();
                        }
                        return;
                    }
                }
                catch
                {
                    // 観測に失敗しても、どちらのデバイスの処理も完了したとは判断できない。
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }

        private async Task WaitForCompletionEventAsync()
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = ThreadPool.RegisterWaitForSingleObject(completionEvent!,
                static (state, _) => ((TaskCompletionSource)state!).TrySetResult(),
                signal, 100, executeOnlyOnce: true);
            try
            {
                await signal.Task.ConfigureAwait(false);
            }
            finally { registration.Unregister(null); }
        }

        private bool IsProducerRemoved()
        {
            try
            {
                return producerDevice.DeviceRemovedReason.Failure;
            }
            catch { return false; }
        }

        private bool IsConsumerRemoved()
        {
            try
            {
                return consumerDevice.DeviceRemovedReason.Failure;
            }
            catch { return false; }
        }

        private void ReleasePending()
        {
            completionEvent?.Dispose();
            completionEvent = null;
            completionFence?.Dispose();
            completionFence = null;
            pendingQuery?.Dispose();
            pendingQuery = null;
            if (retainedTarget != 0)
            {
                Marshal.Release(retainedTarget);
                retainedTarget = 0;
            }
            if (retainedSource != 0)
            {
                try
                {
                    Marshal.Release(retainedSource);
                }
                catch { retainedSourceMemory?.Isolate(); throw; }
                retainedSource = 0;
            }
            retainedSourceMemory?.Dispose();
            retainedSourceMemory = null;
            if (pendingId != 0)
            {
                Pending.TryRemove(pendingId, out _);
                pendingId = 0;
            }
            producerSignalQueued = false;
            consumerCommandsQueued = false;
            completionMarkerQueued = false;
            completionEventRegistered = false;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                if (deferDisposal)
                {
                    return;
                }

                disposed = true;
                ReleasePending();
                DisposeCore();
            }
        }

        private void DisposeCore()
        {
            try
            {
                consumerFence.Dispose();
                producerFence.Dispose();
                sharedOutputView?.Dispose();
                openedTexture.Dispose();
                sharedTexture.Dispose();
                consumerLock.Dispose();
                producerLock.Dispose();
                consumerContext.Dispose();
                producerContext.Dispose();
                consumerDevice.Dispose();
                producerDevice.Dispose();
            }
            catch { memory?.Isolate(); NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { consumerFence, producerFence, sharedOutputView, openedTexture, sharedTexture, consumerLock, producerLock, consumerContext, producerContext, consumerDevice, producerDevice }.OfType<SharpGen.Runtime.ComObject>().Where(r => r.NativePointer != 0)); throw; }
            memory?.Dispose();
            memory = null;
        }

        private void ValidateTexture(ID3D11Texture2D texture, ID3D11Device expectedDevice)
        {
            var desc = texture.Description;
            if (desc.Format != format || desc.Width != width || desc.Height != height
                || desc.ArraySize != 1 || desc.MipLevels != 1
                || desc.SampleDescription.Count != 1 || desc.SampleDescription.Quality != 0)
            {
                throw new NotSupportedException("G4 requires one non-multisampled RGBA32F subresource.");
            }

            using var resource = texture.QueryInterface<IDXGIResource>();
            using var dxgiDevice = resource.GetDevice<IDXGIDevice>();
            if (!SameComObject(dxgiDevice.NativePointer, expectedDevice.NativePointer))
            {
                throw new NotSupportedException("G4 texture belongs to a different device.");
            }
        }

        private static ID3D11Device RetainDevice(ID3D11Device device)
        {
            var pointer = device.NativePointer;
            Marshal.AddRef(pointer);
            try
            {
                return new ID3D11Device(pointer);
            }
            catch
            {
                Marshal.Release(pointer);
                throw;
            }
        }

        private static ID3D11DeviceContext4 RetainContext4(ID3D11Device device)
        {
            var pointer = device.ImmediateContext.NativePointer;
            Marshal.AddRef(pointer);
            ID3D11DeviceContext? context = null;
            try
            {
                context = new ID3D11DeviceContext(pointer);
                return context.QueryInterface<ID3D11DeviceContext4>();
            }
            catch
            {
                if (context is null)
                {
                    Marshal.Release(pointer);
                }

                throw;
            }
            finally { context?.Dispose(); }
        }

        private static long GetAdapterLuid(ID3D11Device device)
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            dxgi.GetAdapter(out var adapter).CheckError();
            using (adapter)
            {
                return adapter.Description.Luid;
            }
        }

        private static double ElapsedMilliseconds(long start, long end) =>
            (end - start) * 1000.0 / Stopwatch.Frequency;

        private static bool SameComObject(nint first, nint second)
        {
            if (first == 0 || second == 0)
            {
                throw new InvalidOperationException($"G4 COM identity is unavailable: first=0x{first:X}, second=0x{second:X}.");
            }

            var iid = UnknownId;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(first, in iid, out var firstUnknown));
            try
            {
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(second, in iid, out var secondUnknown));
                try
                {
                    return firstUnknown == secondUnknown;
                }
                finally { Marshal.Release(secondUnknown); }
            }
            finally { Marshal.Release(firstUnknown); }
        }

        private sealed class G4GpuCopyTimer : IDisposable
        {
            private readonly ID3D11Query producerDisjoint;
            private readonly ID3D11Query producerStart;
            private readonly ID3D11Query producerEnd;
            private readonly ID3D11Query consumerDisjoint;
            private readonly ID3D11Query consumerStart;
            private readonly ID3D11Query consumerEnd;

            internal G4GpuCopyTimer(ID3D11Device producer, ID3D11Device consumer)
            {
                var created = new List<ID3D11Query>();
                try
                {
                    producerDisjoint = Add(producer, QueryType.TimestampDisjoint);
                    producerStart = Add(producer, QueryType.Timestamp);
                    producerEnd = Add(producer, QueryType.Timestamp);
                    consumerDisjoint = Add(consumer, QueryType.TimestampDisjoint);
                    consumerStart = Add(consumer, QueryType.Timestamp);
                    consumerEnd = Add(consumer, QueryType.Timestamp);
                }
                catch
                {
                    for (var index = created.Count - 1; index >= 0; index--)
                    {
                        created[index].Dispose();
                    }

                    throw;
                }

                ID3D11Query Add(ID3D11Device device, QueryType type)
                {
                    var query = device.CreateQuery(type);
                    created.Add(query);
                    return query;
                }
            }

            internal void BeginProducer(ID3D11DeviceContext context)
            {
                context.Begin(producerDisjoint);
                context.End(producerStart);
            }

            internal void EndProducer(ID3D11DeviceContext context)
            {
                context.End(producerEnd);
                context.End(producerDisjoint);
            }

            internal void BeginConsumer(ID3D11DeviceContext context)
            {
                context.Begin(consumerDisjoint);
                context.End(consumerStart);
            }

            internal void EndConsumer(ID3D11DeviceContext context)
            {
                context.End(consumerEnd);
                context.End(consumerDisjoint);
            }

            internal (double ProducerMilliseconds, double ConsumerMilliseconds)? TryCollect(
                ID3D11DeviceContext producer, ID3D11DeviceContext consumer)
            {
                var producerMilliseconds = TryRead(producer, producerDisjoint, producerStart, producerEnd);
                var consumerMilliseconds = TryRead(consumer, consumerDisjoint, consumerStart, consumerEnd);
                return producerMilliseconds is not null && consumerMilliseconds is not null
                    ? (producerMilliseconds.Value, consumerMilliseconds.Value) : null;
            }

            private static double? TryRead(
                ID3D11DeviceContext context, ID3D11Query disjointQuery,
                ID3D11Query startQuery, ID3D11Query endQuery)
            {
                if (!context.GetData(disjointQuery, AsyncGetDataFlags.DoNotFlush,
                        out QueryDataTimestampDisjoint disjoint)
                    || !context.GetData(startQuery, AsyncGetDataFlags.DoNotFlush, out ulong start)
                    || !context.GetData(endQuery, AsyncGetDataFlags.DoNotFlush, out ulong end)
                    || disjoint.Disjoint || disjoint.Frequency == 0 || end < start)
                {
                    return null;
                }

                return (end - start) * 1000.0 / disjoint.Frequency;
            }

            public void Dispose()
            {
                consumerEnd.Dispose();
                consumerStart.Dispose();
                consumerDisjoint.Dispose();
                producerEnd.Dispose();
                producerStart.Dispose();
                producerDisjoint.Dispose();
            }
        }
    }
}
