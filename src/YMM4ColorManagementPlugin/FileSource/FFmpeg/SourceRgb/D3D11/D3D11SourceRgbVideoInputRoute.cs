// 復号フレームの Canonical 変換と画像公開を実行する。
using System.Diagnostics;
using System.IO;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.Vulkan;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.InputFormats;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using SharedOutputPreparationStage = YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11.D3D11CrossDeviceCanonicalBridge.SharedOutputPreparationStage;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.D3D11
{
    internal sealed class D3D11SourceRgbVideoInputRoute : IVideoInputExecutionRoute
    {
        internal const string ProviderId = "video-input/ffmpeg-gpu-canonical-g2";
        internal const string SelectionReason = "gpu-decoded-yuv-canonical-selected";
        internal static readonly TimeSpan PreviewCompletionTimeout = TimeSpan.FromMilliseconds(100);
        internal static readonly TimeSpan PreviewMergedCopyTimeout = TimeSpan.FromMilliseconds(300);
        internal static readonly TimeSpan ExportCompletionTimeout = TimeSpan.FromSeconds(10);
        internal static TimeSpan CompletionTimeoutFor(VideoInputExecutionContext context) =>
            context == VideoInputExecutionContext.Export
                ? ExportCompletionTimeout
                : PreviewCompletionTimeout;
        private static long nextDeviceGeneration;
        private readonly ID3D11Device device;
        private readonly InputMemoryHost? memoryHost;
        private readonly ID2D1DeviceContext d2dContext;
        private readonly D3D11SameDeviceTexturePool pool;
        // 描画スレッドの更新と終了を直列化する。
        private readonly object requiredGate = new();
        private D3D11InputWorkers? cpuInputWorkers;
        private D3D11PendingCanonicalCompletion.DeviceResources? drawCompletionResources;
        private D3D11PendingCanonicalCompletion.DeviceResources? producerCompletionResources;
        private bool executingGpuInput;
        private bool gpuSubmissionStopped;
        private int disposed;

        private D3D11SourceRgbVideoInputRoute(
            ID3D11Device device,
            ID2D1DeviceContext d2dContext,
            D3D11SameDeviceTexturePool pool,
            long adapterLuid,
            long deviceGeneration, InputMemoryHost? memoryHost)
        {
            this.memoryHost = memoryHost;
            this.device = device;
            this.d2dContext = d2dContext;
            this.pool = pool;
            AdapterLuid = adapterLuid;
            DeviceGeneration = deviceGeneration;
        }

        internal long AdapterLuid
        {
            get;
        }
        internal long DeviceGeneration
        {
            get;
        }
        internal bool IsGpuSubmissionStopped => Volatile.Read(ref gpuSubmissionStopped);
        internal Action? BeforeGpuPublicationForTests
        {
            get; set;
        }
        internal Action<SharedOutputPreparationStage>? BeforeSharedOutputPreparationForTests
        {
            get; set;
        }

        public VideoInputRouteCapability Capability
        {
            get;
        } = new(
            VideoInputExecutionRouteKind.GpuCanonical,
            SupportsCpuInput);

        internal static bool SupportsCpuInput(SourceRgbReconstructionPlan plan) =>
            D3D11CpuInputToSourceRgbConverter.Supports(plan);

        public VideoInputRouteSelection Selection
        {
            get;
        } = new(
            VideoInputExecutionRouteKind.GpuCanonical,
            CanonicalExecutionBackend.GpuCanonical,
            ProviderId,
            SelectionReason);

        internal static D3D11SourceRgbVideoInputRoute Create(ID2D1DeviceContext context, InputMemoryHost? memoryHost = null)
        {
            ArgumentNullException.ThrowIfNull(context);
            ID3D11Device? device = null;
            ID2D1DeviceContext? ownedContext = null;
            D3D11SameDeviceTexturePool? pool = null;
            try
            {
                ownedContext = context.QueryInterface<ID2D1DeviceContext>();
                using var d2dDevice = context.Device;
                using var d2dDevice2 = d2dDevice.QueryInterface<ID2D1Device2>();
                using var dxgiDevice = d2dDevice2.DxgiDevice;
                device = dxgiDevice.QueryInterface<ID3D11Device>();
                var adapterLuid = D3D11AdapterIdentity.GetAdapterLuid(device);
                var deviceGeneration = Interlocked.Increment(ref nextDeviceGeneration);
                pool = new(device, ownedContext, adapterLuid, deviceGeneration, memoryHost);
                var route = new D3D11SourceRgbVideoInputRoute(
                    device, ownedContext, pool,
                    adapterLuid, deviceGeneration, memoryHost);
                VideoInputResourceInventory.GpuConverterStarted();
                return route;
            }
            catch
            {
                pool?.Dispose();
                ownedContext?.Dispose();
                device?.Dispose();
                throw;
            }
        }

        public VideoInputExecutionResult Execute(
            DecodedFrame frame, SourceRgbReconstructionPlan plan,
            VideoInputExecutionContext context = VideoInputExecutionContext.Preview) => Execute(frame, plan, context, null);

        internal VideoInputExecutionResult Execute(
            DecodedFrame frame, SourceRgbReconstructionPlan plan, VideoInputExecutionContext context,
            (long Device, long Queue)? orderedDestination, Action<Task>? trackOrderedCleanup = null)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(plan);
            lock (requiredGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (!Capability.Supports(plan))
                {
                    return new(VideoInputExecutionStatus.Unsupported,
                    VideoInputRouteDecision.AbortFrame, null, "gpu-route-requires-supported-raw-input");
                }

                if (gpuSubmissionStopped)
                {
                    return new(VideoInputExecutionStatus.SubmissionStateUnknown,
                    VideoInputRouteDecision.AbortFrame, null, "gpu-device-generation-stopped");
                }

                if (!frame.Storage.HasSameVisibleStorageAs(plan.Source) || frame.Validate() != DecodedFrameValidationFailure.None)
                {
                    return new(VideoInputExecutionStatus.FailedBeforeSubmission, VideoInputRouteDecision.AbortFrame, null, "decoded-frame-contract-invalid");
                }

                D3D11PublicationTargetLease? target = null;
                SourceRgbPublicationCandidate? ordered = null;
                var state = D3D11SubmissionState.BeforeCommandRecording;
                try
                {
                    target = pool.Acquire(frame.Storage.Width, frame.Storage.Height, Vortice.DXGI.Format.R32G32B32A32_Float);
                    var workers = cpuInputWorkers ??= new(device, memoryHost, maximumWorkers: 1);
                    using var worker = workers.TryRentWorker(out var reused)
                        ?? throw new InvalidOperationException("The CPU input worker is unavailable.");
                    var diagnosticsEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
                    var shadersBefore = diagnosticsEnabled ? workers.ShaderCount : 0;
                    var converted = worker.CpuConverter.Convert(frame, plan, target.GetShaderOutput(device),
                        CompletionTimeoutFor(context), value => state = value,
                        CanOrderOnDrawQueue(orderedDestination) ? PublishOrdered : null);
                    if (diagnosticsEnabled)
                    {
                        VideoInputRuntimeDiagnostics.Write(new
                        {
                            timestamp = DateTimeOffset.Now,
                            stopwatchTimestamp = Stopwatch.GetTimestamp(),
                            stopwatchFrequency = Stopwatch.Frequency,
                            kind = "video-input-cpu-conversion-resources",
                            processId = Environment.ProcessId,
                            deviceGeneration = DeviceGeneration,
                            frameId = GpuWaitProbe.CurrentFrameId,
                            storage = frame.Storage.Storage.ToString(),
                            width = frame.Storage.Width,
                            height = frame.Storage.Height,
                            workerCreated = !reused,
                            uploadSetCreated = converted.CreatedUploads,
                            workspaceCreated = converted.CreatedWorkspace,
                            shadersCreated = workers.ShaderCount - shadersBefore,
                        });
                    }

                    var candidate = ordered ?? target.Complete(ProviderId, converted.Reason, integerConstructionValidated: true);
                    ordered = null;
                    return VideoInputExecutionResult.Completed(candidate);
                }
                catch (D3D11PublicationBusyException error)
                {
                    return VideoInputExecutionResult.PublicationBusy(error);
                }
                catch (Exception error)
                {
                    var unknown = state == D3D11SubmissionState.CompletionUnknown || D3D11SubmissionException.IsDeviceLoss(error);
                    if (unknown)
                    {
                        gpuSubmissionStopped = true;
                        target?.Quarantine();
                    }
                    return new(unknown ? VideoInputExecutionStatus.SubmissionStateUnknown :
                            state == D3D11SubmissionState.BeforeCommandRecording ? VideoInputExecutionStatus.FailedBeforeSubmission : VideoInputExecutionStatus.FailedAfterSubmission,
                        VideoInputRouteDecision.AbortFrame, null, unknown ? "gpu-raw-completion-unknown" : "gpu-raw-publication-failed", error);
                }
                finally
                {
                    try { ordered?.Dispose(); }
                    finally { target?.Dispose(); }
                }

                bool PublishOrdered(string reason, D3D11PendingCanonicalCompletion submitted)
                {
                    ordered = CompleteOrdered(target!, reason, submitted, trackOrderedCleanup);
                    return true;
                }
            }
        }

        private D3D11VulkanProResBridge? vulkanBridge;

        internal void PrepareVulkanSharing(FfmpegVulkanFrame frame)
        {
            lock (requiredGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                device.DeviceRemovedReason.CheckError();
                EnsureVulkanBridge(frame);
            }
        }

        private void EnsureVulkanBridge(FfmpegVulkanFrame frame)
        {
            if (vulkanBridge is null || !vulkanBridge.Matches(frame))
            {
                ReleaseVulkanBridge();
                vulkanBridge = new D3D11VulkanProResBridge(device, AdapterLuid, frame, memoryHost);
            }
        }

        internal VideoInputExecutionResult ExecuteVulkanSelection(DecodedFrameSelection selection,
            SourceRgbReconstructionPlan plan, VideoInputExecutionContext context,
            (long Device, long Queue)? orderedDestination = null, Action<Task>? trackOrderedCleanup = null,
            CancellationToken cancellationToken = default)
        {
            var frame = selection.VulkanInput ?? throw new ArgumentException("No Vulkan ProRes frame.", nameof(selection));
            lock (requiredGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                D3D11PublicationTargetLease? target = null;
                SourceRgbPublicationCandidate? ordered = null;
                var state = D3D11SubmissionState.BeforeCommandRecording;
                const string reason = "vulkan-prores-d3d11-shared-planes";
                try
                {
                    if (gpuSubmissionStopped)
                    {
                        return new(VideoInputExecutionStatus.SubmissionStateUnknown, VideoInputRouteDecision.AbortFrame,
                            null, "vulkan-prores-shared-queue-stopped");
                    }
                    if (!selection.Storage.HasSameVisibleStorageAs(plan.Source)
                        || plan.StorageInterpretation != StorageInterpretationPolicy.PlanarYuv422Unsigned10In16Le)
                    {
                        return new(VideoInputExecutionStatus.Unsupported, VideoInputRouteDecision.AbortFrame,
                            null, "vulkan-prores-shared-plan-unsupported");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureVulkanBridge(frame);

                    target = pool.Acquire(selection.Storage.Width, selection.Storage.Height, Format.R32G32B32A32_Float);
                    var workers = cpuInputWorkers ??= new(device, memoryHost, maximumWorkers: 1);
                    using var worker = workers.TryRentWorker(out _)
                        ?? throw new InvalidOperationException("The Vulkan input worker is unavailable.");
                    vulkanBridge!.Convert(worker.Submission, frame, plan, target.GetShaderOutput(device), CompletionTimeoutFor(context),
                        value => state = value, CanOrderOnDrawQueue(orderedDestination) ? PublishOrdered : null,
                        trackOrderedCleanup, cancellationToken);
                    var candidate = ordered ?? target.Complete(ProviderId, reason, integerConstructionValidated: true);
                    ordered = null;
                    return VideoInputExecutionResult.Completed(candidate);
                }
                catch (D3D11PublicationBusyException error)
                {
                    return VideoInputExecutionResult.PublicationBusy(error);
                }
                catch (Exception error)
                {
                    // 例外フィルターは Convert の finally より先に評価されるため、キー返却後に判定する。
                    if (error is OperationCanceledException && cancellationToken.IsCancellationRequested
                        && vulkanBridge?.HandoffIncomplete != true && state == D3D11SubmissionState.BeforeCommandRecording)
                    {
                        throw;
                    }
                    var unknown = state == D3D11SubmissionState.CompletionUnknown
                        || vulkanBridge?.HandoffIncomplete == true || IsVulkanSharingDeviceLoss(error);
                    if (unknown)
                    {
                        gpuSubmissionStopped = true;
                        if (state != D3D11SubmissionState.BeforeCommandRecording)
                        {
                            target?.Quarantine();
                        }
                        ReleaseVulkanBridge(trackOrderedCleanup);
                    }
                    else if (state == D3D11SubmissionState.BeforeCommandRecording)
                    {
                        ReleaseVulkanBridge();
                    }

                    return new(unknown ? VideoInputExecutionStatus.SubmissionStateUnknown :
                        state == D3D11SubmissionState.BeforeCommandRecording
                            ? VideoInputExecutionStatus.FailedBeforeSubmission : VideoInputExecutionStatus.FailedAfterSubmission,
                        VideoInputRouteDecision.AbortFrame, null, "vulkan-prores-d3d11-shared-failed", error);
                }
                finally
                {
                    try { ordered?.Dispose(); }
                    finally { target?.Dispose(); }
                }

                bool PublishOrdered(D3D11PendingCanonicalCompletion submitted)
                {
                    ordered = CompleteOrdered(target!, reason, submitted, trackOrderedCleanup);
                    return true;
                }
            }
        }

        internal static bool IsVulkanSharingDeviceLoss(Exception error) =>
            error is VulkanOperationException { DeviceLost: true } || D3D11SubmissionException.IsDeviceLoss(error);

        private bool CanOrderOnDrawQueue((long Device, long Queue)? destination) =>
            destination is { } queue && pool.MatchesPublicationQueue(queue.Device, queue.Queue);

        private async Task ReleaseAfterCompletionAsync(D3D11PendingCanonicalCompletion pending, Action? release)
        {
            try
            {
                await pending.Completion.ConfigureAwait(false);
                if (!pending.CompletedSuccessfully)
                {
                    throw new IOException("The canceled conversion lost its device before retirement.");
                }
            }
            catch
            {
                Volatile.Write(ref gpuSubmissionStopped, true);
                throw;
            }
            finally
            {
                release?.Invoke();
            }
        }

        private static SourceRgbPublicationCandidate CompleteOrdered(D3D11PublicationTargetLease target,
            string reason, D3D11PendingCanonicalCompletion submitted, Action<Task>? trackOrderedCleanup)
        {
            trackOrderedCleanup?.Invoke(submitted.Completion);
            return target.Complete(ProviderId, reason, submitted, trackOrderedCleanup, integerConstructionValidated: true);
        }

        private void ReleaseVulkanBridge() => ReleaseVulkanBridge(null);

        private void ReleaseVulkanBridge(Action<Task>? trackCleanup)
        {
            var bridge = vulkanBridge;
            vulkanBridge = null;
            bridge?.DisposeAndTrack(trackCleanup);
        }

        private D3D11GpuInputResources? gpuInputResources;
        private static long gpuResourceSetCreations, gpuResourceSetReuses;
        internal static long GpuResourceSetCreations => Interlocked.Read(ref gpuResourceSetCreations);
        internal static long GpuResourceSetReuses => Interlocked.Read(ref gpuResourceSetReuses);

        private D3D11GpuInputResources GetGpuInputResources(ID3D11Device producer, SourceRgbReconstructionPlan plan)
        {
            if (gpuInputResources is { } cached)
            {
                if (cached.Matches(producer, plan))
                {
                    return cached;
                }

                if (cached.IsSubmissionStopped)
                {
                    throw new InvalidOperationException("The GPU generation stopped while preparing a frame.");
                }
            }
            // 寸法や格納形式で公開面を作り直す間も、同じ即時キューのフェンスを保持する。
            drawCompletionResources ??= D3D11PendingCanonicalCompletion.DeviceResources.Rent(device);
            if (producerCompletionResources?.Context.NativePointer != producer.ImmediateContext.NativePointer)
            {
                var previous = producerCompletionResources;
                producerCompletionResources = D3D11PendingCanonicalCompletion.DeviceResources.Rent(producer);
                previous?.Release();
            }

            ReleaseGpuInputResources();
            var created = new D3D11GpuInputResources(producer, device, DeviceGeneration, plan, memoryHost,
                BeforeSharedOutputPreparationForTests);
            gpuInputResources = created;
            return created;
        }

        private static D3D11InputWorkers.WorkerLease? TryRentGpuInputWorker(
            D3D11GpuInputResources resources)
        {
            var lease = resources.TryRentWorker(out var reused);
            if (lease is not null)
            {
                if (reused)
                {
                    Interlocked.Increment(ref gpuResourceSetReuses);
                }
                else
                {
                    Interlocked.Increment(ref gpuResourceSetCreations);
                }
            }

            return lease;
        }

        private void ReleaseGpuInputResources()
        {
            var retired = gpuInputResources;
            gpuInputResources = null;
            retired?.Dispose();
        }

        internal VideoInputExecutionResult ExecuteGpuSelection(
            DecodedFrameSelection selection, SourceRgbReconstructionPlan plan,
            VideoInputExecutionContext context,
            D3D11SourceRgbReconstructionOptions? preparedOptions = null,
            (long Device, long Queue)? orderedDestination = null, Action<Task>? trackOrderedCleanup = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(selection);
            ArgumentNullException.ThrowIfNull(plan);
            lock (requiredGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (selection.GpuInput is not { } input)
                {
                    throw new ArgumentException("The selected frame has no GPU input.", nameof(selection));
                }

                if (gpuSubmissionStopped)
                {
                    return new(VideoInputExecutionStatus.SubmissionStateUnknown,
                        VideoInputRouteDecision.AbortFrame, null, "h1-gpu-device-generation-stopped");
                }

                var options = preparedOptions.GetValueOrDefault();
                if (preparedOptions is null && !D3D11SourceRgbReconstructionOptions.TryCreateDecodedGpuInput(plan, out options, out _))
                {
                    return new(VideoInputExecutionStatus.Unsupported,
                        VideoInputRouteDecision.AbortFrame, null, "gpu-decoded-yuv-plan-unsupported");
                }

                D3D11SubmissionState producerState = D3D11SubmissionState.BeforeCommandRecording;
                D3D11CrossDeviceCanonicalBridge? bridge = null;
                D3D11GpuInputResources? resources = null;
                D3D11PublicationTargetLease? directTarget = null;
                SourceRgbPublicationCandidate? unpublished = null;
                var timingEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
                var stageStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                long conversionEnd = 0;
                long publicationEnd = 0;
                long publicationStart = 0;
                var outcome = "failed";
                var consumerOrdered = false;
                if (executingGpuInput)
                {
                    throw new InvalidOperationException("The GPU input route is already executing.");
                }
                try
                {
                    executingGpuInput = true;
                    resources = gpuInputResources;
                    using var producerDevice = input is IQueuedDecodedGpuInput queued
                        ? queued.RetainProducerDevice()
                        : input.Texture.Device.QueryInterface<ID3D11Device>();
                    resources = GetGpuInputResources(producerDevice, plan);
                    bridge = resources.Bridge;
                    if (bridge.SupportsDirectPublication)
                    {
                        directTarget = pool.TryAcquireShared(bridge, plan.Source.Width, plan.Source.Height);
                    }
                    if (directTarget is null)
                    {
                        // 共有 UAV に対応しない環境では、既存のソフトウェア再復号に戻す。
                        // 描画で保持中の前の面に中間面と次の公開面を足す経路は、2 枠で更新を続けられない。
                        outcome = "shared-publication-unsupported";
                        return new(VideoInputExecutionStatus.Unsupported, VideoInputRouteDecision.AbortFrame, null,
                            "h1-gpu-shared-publication-unsupported");
                    }

                    using var worker = TryRentGpuInputWorker(resources)
                        ?? throw new InvalidOperationException("The required GPU input worker is unavailable.");
                    var output = directTarget.Shared!.ShaderOutput;
                    // 検証読戻しが必要な変換では、変換側が完了と検証結果を確認してから戻る。
                    worker.Converter.ConvertIntoPublication(plan, options, input,
                        new D3D11CompletionBudget(CompletionTimeoutFor(context),
                            context == VideoInputExecutionContext.Preview ? PreviewMergedCopyTimeout : null),
                        output, ObserveSubmission,
                        enqueuePublication: orderedDestination is not null ? TryPublishOrderedDirect : null,
                        cancellationToken: cancellationToken);
                    conversionEnd = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    if (IsGpuSubmissionStopped)
                    {
                        throw new InvalidOperationException("The GPU generation stopped during frame conversion.");
                    }
                    if (!consumerOrdered)
                    {
                        Publish(output.Texture, null);
                    }
                    return Complete();
                }
                catch (D3D11PublicationBusyException error)
                {
                    outcome = "busy";
                    return VideoInputExecutionResult.PublicationBusy(error);
                }
                catch (D3D11WaitCanceledException canceled)
                {
                    outcome = "canceled-pending";
                    var release = directTarget!.QuarantinePendingCompletion();
                    var cleanup = ReleaseAfterCompletionAsync(canceled.Pending, release);
                    trackOrderedCleanup?.Invoke(cleanup);
                    throw;
                }
                catch (OperationCanceledException) when (producerState != D3D11SubmissionState.CompletionUnknown)
                {
                    // 未投入、完了確認済み、または順序付き候補が既に面と完了追跡を引き取った。
                    outcome = "canceled";
                    throw;
                }
                catch (Exception error)
                {
                    var currentCompletionUnknown = producerState == D3D11SubmissionState.CompletionUnknown
                        || bridge?.IsStopped == true || resources?.IsSubmissionStopped == true
                        || D3D11SubmissionException.IsDeviceLoss(error);
                    // 別キューでのコピー完了が不明なら復号世代を停止する。未使用の変換先は返却できる。
                    var unknown = IsGpuSubmissionStopped || currentCompletionUnknown || error is FfmpegD3D11VaCopyException;
                    if (currentCompletionUnknown || producerState == D3D11SubmissionState.Submitted)
                    {
                        // 変換が共有面に書き込んだ可能性がある。公開前の失敗でも再使用させない。
                        directTarget?.Quarantine();
                    }

                    try
                    {
                        ReleaseGpuInputResources();
                    }
                    catch (Exception cleanup) { error.Data["GPU input cache cleanup"] = cleanup; }
                    if (unknown)
                    {
                        Volatile.Write(ref gpuSubmissionStopped, true);
                    }

                    outcome = unknown ? "completion-unknown" : "failed";
                    return new(unknown ? VideoInputExecutionStatus.SubmissionStateUnknown
                            : producerState == D3D11SubmissionState.BeforeCommandRecording
                                ? VideoInputExecutionStatus.FailedBeforeSubmission
                                : VideoInputExecutionStatus.FailedAfterSubmission,
                        VideoInputRouteDecision.AbortFrame, null,
                        unknown ? "h1-gpu-completion-unknown" : "h1-gpu-publication-failed", error);
                }
                finally
                {
                    executingGpuInput = false;
                    try
                    {
                        unpublished?.Dispose();
                    }
                    finally { directTarget?.Dispose(); }
                    if (timingEnabled)
                    {
                        VideoInputRuntimeDiagnostics.Write(new
                        {
                            timestamp = DateTimeOffset.Now,
                            stopwatchStart = stageStart,
                            kind = "video-input-gpu-route-stage",
                            processId = Environment.ProcessId,
                            frameId = GpuWaitProbe.CurrentFrameId,
                            executionDomain = context.ToString(),
                            selectedTimelineTicks = selection.Timing.TimelineTicks,
                            status = outcome,
                            storage = DecodedStorageIdentity.GetStableId(plan.Source.Storage),
                            directPublication = directTarget is not null,
                            fallbackSurfaceAllocated = bridge?.HasFallbackSurface,
                            consumerOrdered,
                            producerCompleted = producerState == D3D11SubmissionState.CompletionConfirmed,
                            unsupportedSharedOutputStage = bridge?.UnsupportedSharedOutputStage?.ToString(),
                            unsupportedSharedOutputHResult = bridge?.UnsupportedSharedOutputHResult,
                            producerCopies = consumerOrdered ? 0 : bridge?.LastProducerCopies,
                            consumerCopies = consumerOrdered ? 0 : bridge?.LastConsumerCopies,
                            conversionAndCompletionCpuTicks = conversionEnd == 0
                                ? (long?)null : conversionEnd - stageStart,
                            publicationAndCompletionCpuTicks = publicationEnd == 0
                                ? (long?)null : publicationEnd - publicationStart,
                            publicationNestedInConversion = directTarget is null || consumerOrdered,
                            totalCpuTicks = Stopwatch.GetTimestamp() - stageStart,
                            stopwatchFrequency = Stopwatch.Frequency,
                        });
                    }
                }

                void ObserveSubmission(D3D11SubmissionState state) => producerState = state;

                void Publish(ID3D11Texture2D texture, InputMemoryShare? memory)
                {
                    publicationStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    BeforeGpuPublicationForTests?.Invoke();
                    unpublished = bridge!.CopyToPublication(texture, pool, ProviderId,
                        $"automatic-{DecodedStorageIdentity.GetStableId(plan.Source.Storage)}-gpu-canonical",
                        CompletionTimeoutFor(context), sourceMemory: memory, directTarget: directTarget,
                        producerCompletedDirectOutput: directTarget is not null, integerConstructionValidated: true);
                    publicationEnd = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                }

                bool TryPublishOrderedDirect(D3D11PendingCanonicalCompletion submitted)
                {
                    publicationStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    if (!bridge!.TryOrderDirectPublication(directTarget!, pool, orderedDestination!.Value, submitted))
                    {
                        return false;
                    }

                    BeforeGpuPublicationForTests?.Invoke();
                    unpublished = CompleteOrdered(directTarget!,
                        $"automatic-{DecodedStorageIdentity.GetStableId(plan.Source.Storage)}-gpu-canonical-ordered",
                        submitted, trackOrderedCleanup);
                    publicationEnd = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                    consumerOrdered = true;
                    return true;
                }

                VideoInputExecutionResult Complete()
                {
                    if (timingEnabled && conversionEnd == 0)
                    {
                        conversionEnd = Stopwatch.GetTimestamp();
                    }
                    var candidate = unpublished ?? throw new InvalidOperationException("GPU publication callback did not produce a frame.");
                    unpublished = null;
                    outcome = "completed";
                    return VideoInputExecutionResult.Completed(candidate);
                }
            }
        }

        public void Dispose()
        {
            lock (requiredGate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                var errors = new List<Exception>();
                InputResourceCleanup.TryDispose(ReleaseVulkanBridge, errors);
                InputResourceCleanup.TryDispose(ReleaseGpuInputResources, errors);
                InputResourceCleanup.TryDispose(() => producerCompletionResources?.Release(), errors);
                InputResourceCleanup.TryDispose(() => drawCompletionResources?.Release(), errors);
                InputResourceCleanup.TryDispose(() => cpuInputWorkers?.Dispose(), errors);
                InputResourceCleanup.TryDispose(pool.Dispose, errors);
                InputResourceCleanup.TryDispose(d2dContext.Dispose, errors);
                InputResourceCleanup.TryDispose(device.Dispose, errors);
                if (errors.Count != 0)
                {
                    throw new AggregateException("The G2 GPU route could not be fully disposed.", errors);
                }

                VideoInputResourceInventory.GpuConverterStopped();
            }
        }
    }
}
