using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Retirement;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    /// <summary>異なる D3D11 デバイス間で公開用テクスチャーを受け渡す。</summary>
    /// <remarks>
    /// 公開面は描画デバイスのプールが所有し、生成側の完了、グラフの切り離し、借用の返却がそろうまで保持する。
    /// </remarks>
    internal sealed partial class D3D11CrossDeviceCanonicalBridge : IDisposable
    {
        private static readonly ConcurrentDictionary<long, D3D11CrossDeviceCanonicalBridge> Pending = new();
        private static long nextPendingId;
        private static long fenceCompletions;
        private static long queryCompletions;
        private static readonly Guid UnknownId = new("00000000-0000-0000-C000-000000000046");
        private readonly object gate = new();
        private readonly ID3D11Device producerDevice;
        private readonly ID3D11Device consumerDevice;
        private readonly ID3D11DeviceContext4 producerContext;
        private readonly ID3D11DeviceContext4 consumerContext;
        private readonly ID3D11Multithread producerLock;
        private readonly ID3D11Multithread consumerLock;
        private readonly D3D11PendingCanonicalCompletion.DeviceResources producerCompletion;
        private readonly D3D11PendingCanonicalCompletion.DeviceResources consumerCompletion;
        private readonly ID3D11Fence consumerFence;
        private readonly Format format;
        private readonly int width;
        private readonly int height;
        private readonly long adapterLuid;
        private readonly long drawDeviceGeneration;
        private readonly InputMemoryHost? memoryHost;
        private readonly bool shaderWritable;
        private readonly Action<SharedOutputPreparationStage>? beforeSharedOutputPreparationForTests;
        private SharedPublicationSurface? fallbackSurface;
        private D3D11SameDeviceTexturePool? fallbackPool;
        private ulong pendingProducerValue;
        private ulong pendingCompletionValue;
        private ID3D11Query? pendingQuery;
        private bool completionReserved;
        private nint retainedSource;
        private InputMemoryShare? retainedSourceMemory;
        private nint retainedTarget;
        private Action? releaseQuarantinedTarget;
        private long pendingId;
        private bool producerSignalQueued;
        private bool consumerCommandsQueued;
        private bool completionMarkerQueued;
        private bool deferDisposal;
        private bool stopped;
        private bool disposed;
        internal enum SharedOutputPreparationStage
        {
            CreateTexture, OpenTexture, CreateOutputView, CreateBitmap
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

            var producerLuid = D3D11AdapterIdentity.GetAdapterLuid(producer);
            var consumerLuid = D3D11AdapterIdentity.GetAdapterLuid(consumer);
            if (producerLuid != consumerLuid || SameComObject(producer.NativePointer, consumer.NativePointer))
            {
                throw new NotSupportedException("Cross-device publication requires distinct D3D11 devices on one adapter.");
            }

            this.width = width;
            this.height = height;
            adapterLuid = producerLuid;
            this.drawDeviceGeneration = drawDeviceGeneration;
            this.memoryHost = memoryHost;
            this.shaderWritable = shaderWritable;
            this.beforeSharedOutputPreparationForTests = beforeSharedOutputPreparationForTests;

            ID3D11Device? ownedProducer = null;
            ID3D11Device? ownedConsumer = null;
            ID3D11DeviceContext4? ownedProducerContext = null;
            ID3D11DeviceContext4? ownedConsumerContext = null;
            ID3D11Multithread? ownedProducerLock = null;
            ID3D11Multithread? ownedConsumerLock = null;
            D3D11PendingCanonicalCompletion.DeviceResources? ownedProducerCompletion = null;
            D3D11PendingCanonicalCompletion.DeviceResources? ownedConsumerCompletion = null;
            try
            {
                ownedProducer = RetainDevice(producer);
                ownedConsumer = RetainDevice(consumer);
                ownedProducerContext = RetainContext4(producer);
                ownedConsumerContext = RetainContext4(consumer);
                ownedProducerLock = ownedProducerContext.QueryInterface<ID3D11Multithread>();
                ownedConsumerLock = ownedConsumerContext.QueryInterface<ID3D11Multithread>();
                ownedProducerLock.SetMultithreadProtected(true);
                ownedConsumerLock.SetMultithreadProtected(true);
                ownedProducerCompletion = D3D11PendingCanonicalCompletion.DeviceResources.Rent(producer);
                ownedConsumerCompletion = D3D11PendingCanonicalCompletion.DeviceResources.Rent(consumer);
                consumerFence = ownedProducerCompletion.OpenOn(ownedConsumerCompletion);
                producerDevice = ownedProducer;
                consumerDevice = ownedConsumer;
                producerContext = ownedProducerContext;
                consumerContext = ownedConsumerContext;
                producerLock = ownedProducerLock;
                consumerLock = ownedConsumerLock;
                producerCompletion = ownedProducerCompletion;
                consumerCompletion = ownedConsumerCompletion;
            }
            catch (Exception primary)
            {
                var errors = new List<Exception>();
                InputResourceCleanup.TryDispose(() => ownedConsumerCompletion?.Release(), errors);
                InputResourceCleanup.TryDispose(() => ownedProducerCompletion?.Release(), errors);
                InputResourceCleanup.TryDispose(() => ownedConsumerLock?.Dispose(), errors);
                InputResourceCleanup.TryDispose(() => ownedProducerLock?.Dispose(), errors);
                InputResourceCleanup.TryDispose(() => ownedConsumerContext?.Dispose(), errors);
                InputResourceCleanup.TryDispose(() => ownedProducerContext?.Dispose(), errors);
                InputResourceCleanup.TryDispose(() => ownedConsumer?.Dispose(), errors);
                InputResourceCleanup.TryDispose(() => ownedProducer?.Dispose(), errors);
                if (errors.Count != 0)
                {
                    throw new AggregateException("Cross-device bridge initialization and cleanup failed.", [primary, .. errors]);
                }
                throw;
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
        internal bool HasFallbackSurface => fallbackSurface is not null;
        internal bool SupportsDirectPublication => shaderWritable && UnsupportedSharedOutputStage is null;
        internal SharedOutputPreparationStage? UnsupportedSharedOutputStage
        {
            get; private set;
        }
        internal int? UnsupportedSharedOutputHResult
        {
            get; private set;
        }

        // コピー経路で変換先としても使える中間面を、公開枠の予算から確保する。
        internal (ID3D11Texture2D? Texture, InputMemoryShare? Memory, ID3D11UnorderedAccessView? View) GetFallbackShaderOutput(
            D3D11SameDeviceTexturePool drawPool)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (stopped)
                {
                    throw new InvalidOperationException("Cross-device bridge generation is stopped after uncertain GPU work.");
                }

                if (SupportsDirectPublication)
                {
                    PrepareFallback(drawPool, shaderWritable: true);
                }

                return fallbackSurface?.WritableOutput is { } output ? (output.Texture, output.Memory, output.View) : default;
            }
        }

        private SharedPublicationSurface? PrepareFallback(D3D11SameDeviceTexturePool drawPool, bool shaderWritable)
        {
            if (fallbackSurface is not null)
            {
                return ReferenceEquals(fallbackPool, drawPool) ? fallbackSurface
                    : throw new InvalidOperationException("The fallback surface belongs to a different publication pool.");
            }

            fallbackSurface = CreateSharedSurface(drawPool, shaderWritable, "video-cross-device-shared-surface", "fallback");
            fallbackPool = fallbackSurface is null ? null : drawPool;
            return fallbackSurface;
        }

        internal bool CanReuseSharedPublicationSurface(SharedPublicationSurface surface)
            => surface.ProducerDevice == producerDevice.NativePointer && surface.ConsumerDevice == consumerDevice.NativePointer
                && surface.DrawDeviceGeneration == drawDeviceGeneration
                && surface.Width == width && surface.Height == height && surface.Format == format;

        // 実際の公開スロットで共有と書き込みの可否を確かめる。空きスロットは描画側が保持する。
        internal SharedPublicationSurface? TryCreateSharedPublicationSurface(D3D11SameDeviceTexturePool drawPool, int targetWidth, int targetHeight)
        {
            if (targetWidth != width || targetHeight != height)
            {
                throw new ArgumentException("The shared surface dimensions differ from the publication target.");
            }

            return SupportsDirectPublication ? CreateSharedSurface(drawPool, shaderWritable: true,
                "video-shared-publication-slot", "shared") : null;
        }

        private SharedPublicationSurface? CreateSharedSurface(
            D3D11SameDeviceTexturePool drawPool, bool shaderWritable, string allocationPurpose, string surfaceKind)
        {
            var physicalSurface = drawPool.ReservePhysicalSurface(width, height, surfaceKind);
            InputMemoryShare? allocation = null;
            ID3D11Texture2D? producerTexture = null;
            ID3D11Texture2D? consumerTexture = null;
            ID3D11UnorderedAccessView? view = null;
            var stage = SharedOutputPreparationStage.CreateTexture;
            try
            {
                allocation = InputMemoryShare.Own(InputResourceMemory.Reserve(memoryHost is null ? null : InputResourceMemory.For(producerDevice, host: memoryHost),
                    checked((long)width * height * 16), 0, allocationPurpose));
                NotifyPreparation();
                producerTexture = producerDevice.CreateTexture2D(new Texture2DDescription(format, width, height, mipLevels: 1,
                    bindFlags: BindFlags.ShaderResource | BindFlags.RenderTarget | (shaderWritable ? BindFlags.UnorderedAccess : BindFlags.None),
                    miscFlags: ResourceOptionFlags.Shared));
                physicalSurface.Commit();
                allocation?.Commit();
                using var sharedResource = producerTexture.QueryInterface<IDXGIResource>();
                stage = SharedOutputPreparationStage.OpenTexture;
                NotifyPreparation();
                consumerTexture = consumerDevice.OpenSharedResource<ID3D11Texture2D>(sharedResource.SharedHandle);
                ValidateTexture(producerTexture, producerDevice);
                ValidateTexture(consumerTexture, consumerDevice);
                if (shaderWritable)
                {
                    stage = SharedOutputPreparationStage.CreateOutputView;
                    NotifyPreparation();
                    view = producerDevice.CreateUnorderedAccessView(producerTexture);
                }

                return new SharedPublicationSurface(producerDevice.NativePointer, consumerDevice.NativePointer, drawDeviceGeneration,
                    width, height, format, producerTexture, consumerTexture, view, allocation, physicalSurface);
            }
            catch (Exception error)
            {
                try
                {
                    view?.Dispose();
                    consumerTexture?.Dispose();
                    producerTexture?.Dispose();
                }
                catch (Exception cleanup)
                {
                    allocation?.Isolate();
                    NativeResourceIsolation.Retain(new SharpGen.Runtime.ComObject?[] { view, consumerTexture, producerTexture }
                        .OfType<SharpGen.Runtime.ComObject>().Where(value => value.NativePointer != 0));
                    throw new AggregateException(error, cleanup);
                }
                finally { allocation?.Dispose(); }
                physicalSurface.Dispose();

                if (shaderWritable && TryDisableDirectPublication(error, stage))
                {
                    return null;
                }

                throw;
            }

            void NotifyPreparation()
            {
                if (shaderWritable)
                {
                    beforeSharedOutputPreparationForTests?.Invoke(stage);
                }
            }
        }

        internal bool TryDisableDirectPublication(Exception error, SharedOutputPreparationStage stage = SharedOutputPreparationStage.CreateBitmap)
        {
            if (error.HResult is not (unchecked((int)0x80070057) // E_INVALIDARG
                or unchecked((int)0x887A0004) // DXGI_ERROR_UNSUPPORTED
                or unchecked((int)0x80070032) // ERROR_NOT_SUPPORTED
                or unchecked((int)0x80004001))) // E_NOTIMPL
            {
                return false;
            }

            CheckDeviceAvailability(producerDevice);
            CheckDeviceAvailability(consumerDevice);
            UnsupportedSharedOutputStage = stage;
            UnsupportedSharedOutputHResult = error.HResult;
            return true;
        }
        internal static int PendingCount => Pending.Count;
        internal static long FenceCompletions => Interlocked.Read(ref fenceCompletions);
        internal static long QueryCompletions => Interlocked.Read(ref queryCompletions);
        internal Func<bool>? IsProducerRemovedForTests { get; set; }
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
        internal CrossDeviceTransferTiming? LastTiming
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

        internal bool TryOrderDirectPublication(D3D11PublicationTargetLease target, D3D11SameDeviceTexturePool pool,
            (long Device, long Queue) destination, D3D11PendingCanonicalCompletion submitted)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (stopped || !pool.MatchesPublicationQueue(destination.Device, destination.Queue)
                    || !target.IsOwnedBy(pool) || target.Shared is not { } shared || !CanReuseSharedPublicationSurface(shared))
                {
                    return false;
                }

                var value = submitted.GetSubmittedValue(producerCompletion);
                if (value == 0)
                {
                    return false;
                }

                try
                {
                    CheckDeviceAvailability(producerDevice);
                    CheckDeviceAvailability(consumerDevice);
                    // 描画側はこの提出だけの完了値に依存させる。
                    consumerLock.Enter();
                    try
                    {
                        consumerContext.Wait(consumerFence, value);
                    }
                    finally { consumerLock.Leave(); }
                }
                catch
                {
                    stopped = true;
                    throw;
                }
                return true;
            }
        }

        internal SourceRgbPublicationCandidate CopyToPublication(
            ID3D11Texture2D source,
            D3D11SameDeviceTexturePool drawPool,
            string providerId,
            string selectionReason,
            TimeSpan timeout,
            CancellationToken cancellationToken = default, InputMemoryShare? sourceMemory = null,
            D3D11PublicationTargetLease? directTarget = null, bool producerCompletedDirectOutput = false,
            bool integerConstructionValidated = false)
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
                    throw new InvalidOperationException("Cross-device bridge generation is stopped after uncertain GPU work.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (drawPool.AdapterLuid != adapterLuid
                    || drawPool.DeviceGeneration != drawDeviceGeneration)
                {
                    throw new NotSupportedException("Cross-device draw pool adapter or device generation changed.");
                }

                if (directTarget is not null && (!directTarget.IsOwnedBy(drawPool)
                    || directTarget.Shared is not { } direct || !CanReuseSharedPublicationSurface(direct)
                    || direct.ProducerTexture.NativePointer != source.NativePointer
                    || direct.ConsumerTexture.NativePointer != directTarget.Texture.NativePointer))
                {
                    throw new InvalidOperationException("The shared publication target does not match the converted texture.");
                }
                if (directTarget is null)
                {
                    if (producerCompletedDirectOutput)
                    {
                        throw new ArgumentException("A completed output requires its direct publication lease.", nameof(directTarget));
                    }
                    ValidateTexture(source, producerDevice);
                }
                else if (producerCompletedDirectOutput)
                {
                    // 書き込み側で Flush と完了を確認済みの共有面。描画側のコピーや完了マーカーは発行不要。
                    CheckDeviceAvailability(consumerDevice);
                    return directTarget.Complete(providerId, selectionReason,
                        integerConstructionValidated: integerConstructionValidated);
                }

                using var gpuTimer = CaptureGpuTimingForTests
                    ? new CrossDeviceCopyTimer(producerDevice, consumerDevice) : null;
                using var acquired = directTarget is null ? drawPool.Acquire(width, height, format) : null;
                var target = directTarget ?? acquired!;
                var transferSurface = directTarget is null
                    ? PrepareFallback(drawPool, shaderWritable: false)!
                    : null;
                var submitted = false;
                var completionConfirmed = false;
                try
                {
                    if (directTarget is null)
                    {
                        ValidateTexture(target.Texture, consumerDevice);
                    }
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
                        if (transferSurface is not null && source.NativePointer != transferSurface.ProducerTexture.NativePointer)
                        {
                            producerContext.CopyResource(transferSurface.ProducerTexture, source);
                            LastProducerCopies++;
                        }
                        gpuTimer?.EndProducer(producerContext);
                        producerCopyRecorded = Stopwatch.GetTimestamp();
                        pendingProducerValue = producerCompletion.Signal();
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
                            waitForTests(consumerContext, consumerFence, pendingProducerValue);
                        }
                        else
                        {
                            consumerContext.Wait(consumerFence, pendingProducerValue);
                        }

                        var consumerWaitRegistered = Stopwatch.GetTimestamp();
                        gpuTimer?.BeginConsumer(consumerContext);
                        if (transferSurface is not null)
                        {
                            consumerContext.CopyResource(target.Texture, transferSurface.ConsumerTexture);
                            LastConsumerCopies++;
                        }
                        gpuTimer?.EndConsumer(consumerContext);
                        var consumerCopyRecorded = Stopwatch.GetTimestamp();
                        SubmitCompletionMarker();
                        var consumerSubmitEnd = Stopwatch.GetTimestamp();
                        var waitTrace = GpuWaitProbe.Begin("publication-copy");
                        waitTrace?.Submitted();
                        // 完了を観測する間は、受け手の即時キューを他の提出に戻す。
                        consumerLock.Leave();
                        consumerLockHeld = false;
                        WaitForCompletion(timeout, cancellationToken, waitTrace);
                        completionConfirmed = true;
                        var completionEnd = Stopwatch.GetTimestamp();
                        if (gpuTimer is not null)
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

                        ReleasePending(reuseCompletion: true);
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
                            target.Quarantine();
                        }
                        else
                        {
                            releaseQuarantinedTarget = target.QuarantinePendingCompletion();
                            ArmRetirement();
                        }
                    }
                    else
                    {
                        ReleasePending();
                        // 直接公開先は変換の時点ですでに GPU が書き込んでいる場合がある。
                        // 呼び出し元が変換側の状態を確認してから返却方法を決める。
                    }
                    throw;
                }
            }
        }

        private void ValidateTexture(ID3D11Texture2D texture, ID3D11Device expectedDevice)
        {
            var desc = texture.Description;
            if (desc.Format != format || desc.Width != width || desc.Height != height
                || desc.ArraySize != 1 || desc.MipLevels != 1
                || desc.SampleDescription.Count != 1 || desc.SampleDescription.Quality != 0)
            {
                throw new NotSupportedException("Cross-device publication requires one non-multisampled RGBA32F subresource.");
            }

            using var resource = texture.QueryInterface<IDXGIResource>();
            using var dxgiDevice = resource.GetDevice<IDXGIDevice>();
            if (!SameComObject(dxgiDevice.NativePointer, expectedDevice.NativePointer))
            {
                throw new NotSupportedException("The shared publication texture belongs to a different device.");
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

        private static double ElapsedMilliseconds(long start, long end) =>
            (end - start) * 1000.0 / Stopwatch.Frequency;

        private static bool SameComObject(nint first, nint second)
        {
            if (first == 0 || second == 0)
            {
                throw new InvalidOperationException($"Cross-device COM identity is unavailable: first=0x{first:X}, second=0x{second:X}.");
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
    }
}
