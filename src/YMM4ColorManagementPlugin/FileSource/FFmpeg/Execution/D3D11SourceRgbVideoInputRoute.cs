// GPU復号フレームのCanonical変換と画像公開を実行する。
using System.Diagnostics;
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

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed class D3D11SourceRgbVideoInputRoute : IVideoInputExecutionRoute
    {
        internal const string ProviderId = "video-input/ffmpeg-gpu-canonical-g2";
        internal const string SelectionReason = "gpu-decoded-yuv-canonical-selected";
        internal static readonly TimeSpan PreviewCompletionTimeout = TimeSpan.FromMilliseconds(100);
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
        private readonly object lifecycleGate = new();
        private bool executingGpuInput;
        private bool h1SubmissionStopped;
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
        internal D3D11SameDeviceTexturePool Pool => pool;
        internal bool IsH1SubmissionStopped
        {
            get
            {
                lock (lifecycleGate)
                {
                    return h1SubmissionStopped;
                }
            }
        }
        internal Action? BeforeGpuPublicationForTests
        {
            get; set;
        }
        internal Action<SharedOutputPreparationStage>? BeforeSharedOutputPreparationForTests
        {
            get; set;
        }
        internal D3D11GpuInputResources? GpuInputResourcesForTests => gpuInputResources;

        public VideoInputRouteCapability Capability
        {
            get;
        } = new(
            VideoInputExecutionRouteKind.GpuCanonical,
            SupportsCpuInput);

        internal static bool SupportsCpuInput(SourceRgbReconstructionPlan plan) =>
            D3D11CpuPackedRgbToSourceRgbConverter.Supports(plan) || D3D11CpuPlanarRgbToSourceRgbConverter.Supports(plan)
            || D3D11CpuPlanarYuvToSourceRgbConverter.Supports(plan) || D3D11CpuSemiPlanarYuvToSourceRgbConverter.Supports(plan);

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
                var adapterLuid = GetAdapterLuid(device);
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
            VideoInputExecutionContext context = VideoInputExecutionContext.Preview)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(plan);
            lock (lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (!Capability.Supports(plan))
                {
                    return new(VideoInputExecutionStatus.Unsupported,
                    VideoInputRouteDecision.AbortFrame, null, "gpu-route-requires-supported-raw-input");
                }

                if (h1SubmissionStopped)
                {
                    return new(VideoInputExecutionStatus.SubmissionStateUnknown,
                    VideoInputRouteDecision.AbortFrame, null, "gpu-device-generation-stopped");
                }

                if (!frame.Storage.HasSameVisibleStorageAs(plan.Source) || frame.Validate() != DecodedFrameValidationFailure.None)
                {
                    return new(VideoInputExecutionStatus.FailedBeforeSubmission, VideoInputRouteDecision.AbortFrame, null, "decoded-frame-contract-invalid");
                }

                D3D11PublicationTargetLease? target = null;
                var state = D3D11SubmissionState.BeforeCommandRecording;
                try
                {
                    target = pool.Acquire(frame.Storage.Width, frame.Storage.Height, Vortice.DXGI.Format.R32G32B32A32_Float);
                    using var producer = new D3D11DeviceSubmissionOwner(device, memoryHost);
                    var planar = D3D11CpuPlanarRgbToSourceRgbConverter.Supports(plan);
                    var yuv = D3D11CpuPlanarYuvToSourceRgbConverter.Supports(plan);
                    var semi = D3D11CpuSemiPlanarYuvToSourceRgbConverter.Supports(plan);
                    if (semi)
                    {
                        D3D11CpuSemiPlanarYuvToSourceRgbConverter.ConvertAndWait(producer, frame, plan, target.Texture,
                        CompletionTimeoutFor(context), value => state = value);
                    }
                    else if (yuv)
                    {
                        D3D11CpuPlanarYuvToSourceRgbConverter.ConvertAndWait(producer, frame, plan, target.Texture,
                        CompletionTimeoutFor(context), value => state = value);
                    }
                    else if (planar)
                    {
                        D3D11CpuPlanarRgbToSourceRgbConverter.ConvertAndWait(producer, frame, plan, target.Texture,
                        CompletionTimeoutFor(context), value => state = value);
                    }
                    else
                    {
                        D3D11CpuPackedRgbToSourceRgbConverter.ConvertAndWait(producer, frame, plan, target.Texture,
                        CompletionTimeoutFor(context), value => state = value);
                    }

                    return VideoInputExecutionResult.Completed(target.Complete(ProviderId,
                        semi ? "gpu-uploaded-semiplanar-yuv-canonical-selected" : yuv ? "gpu-uploaded-planar-yuv-canonical-selected" :
                            planar ? "gpu-uploaded-planar-rgb-canonical-selected" : "gpu-uploaded-packed-rgb-canonical-selected"));
                }
                catch (Exception error)
                {
                    var unknown = state == D3D11SubmissionState.CompletionUnknown || D3D11SubmissionException.IsDeviceLoss(error);
                    if (unknown)
                    {
                        h1SubmissionStopped = true;
                        target?.Quarantine();
                    }
                    return new(unknown ? VideoInputExecutionStatus.SubmissionStateUnknown :
                            state == D3D11SubmissionState.BeforeCommandRecording ? VideoInputExecutionStatus.FailedBeforeSubmission : VideoInputExecutionStatus.FailedAfterSubmission,
                        VideoInputRouteDecision.AbortFrame, null, unknown ? "gpu-raw-completion-unknown" : "gpu-raw-publication-failed", error);
                }
                finally { target?.Dispose(); }
            }
        }

        private D3D11VulkanProResBridge? vulkanBridge;

        internal VideoInputExecutionResult ExecuteVulkanSelection(DecodedFrameSelection selection,
            SourceRgbReconstructionPlan plan, VideoInputExecutionContext context)
        {
            var frame = selection.VulkanInput ?? throw new ArgumentException("No Vulkan ProRes frame.", nameof(selection));
            lock (lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                D3D11PublicationTargetLease? target = null;
                var state = D3D11SubmissionState.BeforeCommandRecording;
                try
                {
                    if (h1SubmissionStopped
                        || !selection.Storage.HasSameVisibleStorageAs(plan.Source)
                        || !D3D11CpuPlanarYuvToSourceRgbConverter.Supports(plan))
                    {
                        return new(VideoInputExecutionStatus.Unsupported, VideoInputRouteDecision.AbortFrame,
                            null, "vulkan-prores-shared-plan-unsupported");
                    }

                    if (vulkanBridge is null || !vulkanBridge.Matches(frame))
                    {
                        ReleaseVulkanBridge();
                        vulkanBridge = new D3D11VulkanProResBridge(device, AdapterLuid, frame, memoryHost);
                    }

                    target = pool.Acquire(selection.Storage.Width, selection.Storage.Height, Format.R32G32B32A32_Float);
                    using var producer = new D3D11DeviceSubmissionOwner(device, memoryHost);
                    vulkanBridge.ConvertAndWait(producer, frame, plan, target.Texture, CompletionTimeoutFor(context),
                        value => state = value);
                    var candidate = target.Complete(ProviderId, "vulkan-prores-d3d11-shared-planes");
                    return VideoInputExecutionResult.Completed(candidate);
                }
                catch (Exception error)
                {
                    var unknown = state == D3D11SubmissionState.CompletionUnknown
                        || vulkanBridge?.CopyInFlight == true || D3D11SubmissionException.IsDeviceLoss(error);
                    if (unknown)
                    {
                        h1SubmissionStopped = true;
                        target?.Quarantine();
                        ReleaseVulkanBridge();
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
                finally { target?.Dispose(); }
            }
        }

        private void ReleaseVulkanBridge()
        {
            var bridge = vulkanBridge;
            vulkanBridge = null;
            bridge?.Dispose();
        }

        private D3D11GpuInputResources? gpuInputResources;
        private static long gpuResourceSetCreations, gpuResourceSetReuses;
        internal static long GpuResourceSetCreations => Interlocked.Read(ref gpuResourceSetCreations);
        internal static long GpuResourceSetReuses => Interlocked.Read(ref gpuResourceSetReuses);

        private D3D11GpuInputResources GetGpuInputResources(ID3D11Device producer, SourceRgbReconstructionPlan plan, bool preferDirectSharedOutput)
        {
            if (gpuInputResources is { } cached && cached.Matches(producer, plan, preferDirectSharedOutput))
            {
                if (cached.ReuseOrReplaceWorker())
                {
                    Interlocked.Increment(ref gpuResourceSetReuses);
                }
                else
                {
                    Interlocked.Increment(ref gpuResourceSetCreations);
                }

                return cached;
            }
            ReleaseGpuInputResources();
            var created = new D3D11GpuInputResources(producer, device, DeviceGeneration, plan, memoryHost,
                preferDirectSharedOutput, BeforeSharedOutputPreparationForTests);
            gpuInputResources = created;
            Interlocked.Increment(ref gpuResourceSetCreations);
            return created;
        }

        private void ReleaseGpuInputResources()
        {
            var retired = gpuInputResources;
            gpuInputResources = null;
            retired?.Dispose();
        }

        internal VideoInputExecutionResult ExecuteGpuSelection(
            DecodedFrameSelection selection, SourceRgbReconstructionPlan plan,
            VideoInputExecutionContext context)
        {
            ArgumentNullException.ThrowIfNull(selection);
            ArgumentNullException.ThrowIfNull(plan);
            lock (lifecycleGate)
            {
                ObjectDisposedException.ThrowIf(disposed != 0, this);
                if (selection.GpuInput is not { } input)
                {
                    throw new ArgumentException("The selected frame has no GPU input.", nameof(selection));
                }

                if (h1SubmissionStopped)
                {
                    return new(VideoInputExecutionStatus.SubmissionStateUnknown,
                        VideoInputRouteDecision.AbortFrame, null, "h1-gpu-device-generation-stopped");
                }

                var supported = D3D11SourceRgbReconstructionOptions.TryCreateDecodedGpuInput(
                    plan, out _, out _);
                if (!supported)
                {
                    return new(VideoInputExecutionStatus.Unsupported,
                        VideoInputRouteDecision.AbortFrame, null, "gpu-decoded-yuv-plan-unsupported");
                }

                D3D11SubmissionState producerState = D3D11SubmissionState.BeforeCommandRecording;
                D3D11CrossDeviceCanonicalBridge? bridge = null;
                D3D11GpuInputResources? resources = null;
                SourceRgbPublicationCandidate? unpublished = null;
                var timingEnabled = VideoInputRuntimeDiagnostics.IsEnabled;
                var stageStart = timingEnabled ? Stopwatch.GetTimestamp() : 0;
                long conversionEnd = 0;
                long publicationEnd = 0;
                long publicationStart = 0;
                var outcome = "failed";
                var preferDirectSharedOutput = context == VideoInputExecutionContext.Preview;
                if (executingGpuInput)
                {
                    throw new InvalidOperationException("The GPU input route is already executing.");
                }

                executingGpuInput = true;
                try
                {
                    using var producerDevice = input is IQueuedDecodedGpuInput queued
                        ? queued.RetainProducerDevice()
                        : input.Texture.Device.QueryInterface<ID3D11Device>();
                    resources = GetGpuInputResources(producerDevice, plan, preferDirectSharedOutput);
                    using var canonical = resources.Converter.ConvertAndWait(plan, input,
                        selection.Timing, CompletionTimeoutFor(context),
                        observeSubmissionState: state => producerState = state,
                        publish: (texture, memory) =>
                        {
                            if (timingEnabled)
                            {
                                publicationStart = Stopwatch.GetTimestamp();
                            }

                            BeforeGpuPublicationForTests?.Invoke();
                            bridge = resources.Bridge;
                            unpublished = bridge.CopyToPublication(texture, pool, ProviderId,
                                $"automatic-{DecodedStorageIdentity.GetStableId(plan.Source.Storage)}-gpu-canonical",
                                CompletionTimeoutFor(context), sourceMemory: memory);
                            if (timingEnabled)
                            {
                                publicationEnd = Stopwatch.GetTimestamp();
                            }
                        }, publicationOutput: resources.Bridge.ShaderOutput);
                    if (timingEnabled)
                    {
                        conversionEnd = Stopwatch.GetTimestamp();
                    }

                    {
                        var candidate = unpublished ?? throw new InvalidOperationException("GPU publication callback did not produce a frame.");
                        unpublished = null;
                        outcome = "completed";
                        return VideoInputExecutionResult.Completed(candidate);
                    }
                }
                catch (Exception error)
                {
                    var unknown = producerState == D3D11SubmissionState.CompletionUnknown
                        || bridge?.IsStopped == true || D3D11SubmissionException.IsDeviceLoss(error);
                    try
                    {
                        ReleaseGpuInputResources();
                    }
                    catch (Exception cleanup) { error.Data["GPU input cache cleanup"] = cleanup; }
                    if (unknown)
                    {
                        h1SubmissionStopped = true;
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
                    unpublished?.Dispose();
                    if (timingEnabled)
                    {
                        VideoInputRuntimeDiagnostics.Write(new
                        {
                            timestamp = DateTimeOffset.Now,
                            stopwatchStart = stageStart,
                            kind = "video-input-gpu-route-stage",
                            processId = Environment.ProcessId,
                            frameId = H1WaitProbe.CurrentFrameId,
                            executionDomain = context.ToString(),
                            selectedTimelineTicks = selection.Timing.TimelineTicks,
                            status = outcome,
                            preferDirectSharedOutput,
                            directSharedOutput = resources?.Bridge.ShaderOutput.View is not null,
                            unsupportedSharedOutputStage = resources?.UnsupportedSharedOutputStage?.ToString(),
                            unsupportedSharedOutputHResult = resources?.UnsupportedSharedOutputHResult,
                            producerCopies = bridge?.LastProducerCopies,
                            consumerCopies = bridge?.LastConsumerCopies,
                            conversionAndCompletionCpuTicks = conversionEnd == 0
                                ? (long?)null : conversionEnd - stageStart,
                            publicationAndCompletionCpuTicks = publicationEnd == 0
                                ? (long?)null : publicationEnd - publicationStart,
                            publicationNestedInConversion = true,
                            totalCpuTicks = Stopwatch.GetTimestamp() - stageStart,
                            stopwatchFrequency = Stopwatch.Frequency,
                        });
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (lifecycleGate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                {
                    return;
                }

                var errors = new List<Exception>();
                TryDispose(ReleaseVulkanBridge, errors);
                TryDispose(ReleaseGpuInputResources, errors);
                TryDispose(pool.Dispose, errors);
                TryDispose(d2dContext.Dispose, errors);
                TryDispose(device.Dispose, errors);
                if (errors.Count != 0)
                {
                    throw new AggregateException("The G2 GPU route could not be fully disposed.", errors);
                }

                VideoInputResourceInventory.GpuConverterStopped();
            }
        }

        private static long GetAdapterLuid(ID3D11Device device)
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            dxgiDevice.GetAdapter(out var adapter).CheckError();
            using (adapter)
            {
                return adapter.Description.Luid;
            }
        }

        private static void TryDispose(Action action, List<Exception> errors)
        {
            try
            {
                action();
            }
            catch (Exception error) { errors.Add(error); }
        }
    }
}
