using YMM4ColorManagementPlugin.Rendering.DirectX;
using ID2D1Bitmap1 = Vortice.Direct2D1.ID2D1Bitmap1;
using Vortice.Direct3D;
using Vortice.Direct3D11;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing
{
    /// <summary>ジョブの GPU フレームプールと出力処理器を所有します。</summary>
    internal sealed class WriterOutputRouteRuntime : IDisposable
    {
        private readonly ResolvedOutputImagePlan imagePlan;
        private readonly GpuOutputSupportDecision gpuSupport;
        internal FramePipelinePlan Frames { get; private set; }
        private PackedFramePool? packed;
        private readonly CancellationToken cancellation;
        private WriterRgbFramePool? gpuPool;
        private GpuOutputProcessor? gpuProcessor;
        private NativeFrameProcessor? direct;
        private WriterFramePipeline<QueuedFrame>? workers;
        internal IWriterFramePipeline? Workers => workers;
        internal Exception? WorkerFailure => workers?.Failure;
        internal void ThrowIfFaulted() => workers?.ThrowIfFaulted();

        private sealed record QueuedFrame(WriterRgbFramePool.Frame Frame, IWriterPipelineStageObserver? Observer) : IDisposable
        {
            public void Dispose() => Frame.Dispose();
        }

        private int initialized, disposed;

        internal WriterOutputRouteRuntime(ResolvedOutputImagePlan imagePlan, GpuOutputSupportDecision gpuSupport,
            FramePipelinePlan frames, CancellationToken cancellation)
        {
            this.imagePlan = imagePlan ?? throw new ArgumentNullException(nameof(imagePlan));
            this.gpuSupport = gpuSupport ?? throw new ArgumentNullException(nameof(gpuSupport));
            Frames = frames;
            this.cancellation = cancellation;
        }

        internal long AdapterLuid => gpuPool?.AdapterLuid ?? 0;
        internal bool IsInitialized => Volatile.Read(ref initialized) != 0;
        internal int GpuAvailableCount => gpuPool?.AvailableCount ?? 0;
        internal int GpuQuarantinedCount => gpuPool?.QuarantinedCount ?? 0;
        internal int GpuCleanupFailureCount => gpuPool?.CleanupFailureCount ?? 0;
        internal long SubmittedGpuCommandCount => gpuPool?.SubmittedCopyCount ?? 0;

        /// <summary>最初の入力面で予算とデバイスを確認し、送信先に対応するワーカーまで構築します。</summary>
        internal static WriterOutputRouteRuntime Open(FFmpegWriterExecutionPlan plan, FfmpegEncodingSession sender,
            ID2D1Bitmap1? bitmap, Func<ID3D11Device, int, int, IColorTextureTransform>? colorFactory, FrameMemoryBudget? budget,
            NativeVideoFactory? nativeFactory, WriterPipelineMetrics? metrics, CancellationToken cancellation)
        {
            var frames = FramePipelinePlan.Create(plan.Video!, plan.Image!, bitmap is null, budget);
            var route = new WriterOutputRouteRuntime(plan.Image!, plan.Support!, frames, cancellation);
            if (metrics is not null)
            {
                metrics.NativeCandidate = plan.Candidate.Reason;
                metrics.NativeDecision = !plan.Candidate.IsNative ? plan.Candidate.Reason
                    : bitmap is null || colorFactory is null || nativeFactory is null ? "managed-input-unavailable" : "pending";
            }
            if (bitmap is null)
            {
                route.InitializeStandard(sender);
            }
            else
            {
                // 直接入力を試すときは入力コピーとパックの完了を Event Query で待つ。
                route.Initialize(bitmap, colorFactory, null, sender,
                    plan.Candidate.IsNative && nativeFactory is not null
                        ? pool => sender.TryOpenNative(nativeFactory, new(pool.Device, pool.Completions, pool.Memory,
                            budget, route.Frames.InputDepth), plan.Candidate)
                        : null, metrics);
            }

            metrics?.Depths = route.Frames;
            return route;
        }

        private void InitializeStandard(FfmpegEncodingSession sender)
        {
            D3D11.D3D11CreateDevice(0, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out var created).CheckError();
            using var device = created!;
            if (WriterMemoryServices.ObserveBudget(device) is { } available)
            {
                Frames = Frames.Fit(imagePlan, standardInput: true, available);
            }

            InitializeCore(() => WriterRgbFramePool.CreateStandard(device, imagePlan.SourceWidth,
                imagePlan.SourceHeight, Frames.InputDepth, cancellation), colorFactory: null, sender);
        }

        internal void Initialize(ID2D1Bitmap1 bitmap,
            Func<ID3D11Device, int, int, IColorTextureTransform>? colorFactory, WriterMemoryServices? memory,
            FfmpegEncodingSession? sender = null, Func<WriterRgbFramePool, NativeVideoOutput?>? openNative = null,
            WriterPipelineMetrics? metrics = null) =>
            InitializeCore(() => WriterRgbFramePool.Create(bitmap, Frames.InputDepth, cancellation,
                memory, useQuery: openNative is not null), colorFactory, sender, openNative, metrics);

        private void InitializeCore(Func<WriterRgbFramePool> createPool, Func<ID3D11Device, int, int, IColorTextureTransform>? colorFactory,
            FfmpegEncodingSession? sender, Func<WriterRgbFramePool, NativeVideoOutput?>? openNative = null,
            WriterPipelineMetrics? metrics = null)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (Interlocked.CompareExchange(ref initialized, 1, 0) != 0)
            {
                return;
            }

            while (true)
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    gpuPool = createPool();
                    var memory = gpuPool.Memory;
                    if (openNative is not null && colorFactory is not null)
                    {
                        GpuOutputRuntimeCapabilities.Require(gpuPool.Device);
                        if (openNative(gpuPool) is { } output)
                        {
                            direct = new(gpuPool, output, imagePlan, colorFactory);
                            Frames = Frames with { ReadbackDepth = 0, PackedDepth = 0 };
                            gpuPool.SlotWaitTimeout = TimeSpan.FromSeconds(10);
                            metrics?.NativeVideo = true;
                            workers = new(Frames.InputDepth,
                                (item, _, repeat, token) => direct.Encode(item.Frame, repeat, item.Observer, token),
                                () =>
                                {
                                    using var drain = metrics?.Measure(WriterStage.NativeFlush);
                                    output.Complete(cancellation);
                                }, cancellation);
                            return;
                        }
                    }
                    var transform = colorFactory ?? ((device, width, height) =>
                        new StandardSdrColorBackend(device, width, height, imagePlan.ColorTransform, memory));
                    gpuProcessor = GpuOutputPipelineFactory.Create(gpuPool.Device, imagePlan, gpuSupport, transform,
                        memory, gpuPool.Completions, Frames.ReadbackDepth);
                    packed = new PackedFramePool(Frames.PackedDepth, Frames.ByteCount,
                        length => memory.AllocateBytes(length, "writer-packed-output"));
                    WriterOutputRouteInitializationTestHooks.Inject("after-gpu-route");
                    if (sender is not null)
                    {
                        workers = new(Frames.ReadbackDepth, packed,
                            (item, index) => Submit(item.Frame, index, item.Observer),
                            (item, index, bytes, token) => Read(index, bytes, token, item.Observer),
                            item => Quarantine(item.Frame), sender.WriteVideo, cancellation,
                            stopSender: sender.Abort, completeSender: sender.CompleteStdin, discard: gpuProcessor.Discard);
                        packed = null;
                    }
                    return;
                }
                catch (Exception error)
                {
                    var failures = new List<Exception> { error };
                    ReleaseResources(failures);
                    if (failures.Count != 1)
                    {
                        Volatile.Write(ref initialized, 0);
                        throw new AggregateException("Writer output route initialization and rollback failed.", failures);
                    }

                    // スロット単位の容量不足だけを対象にする。解放の失敗やデバイス喪失は再試行しない。
                    if (error is FrameSlotCapacityException { IsExtra: true })
                    {
                        Frames = Frames.ReduceTo(Frames.MaxDepth - 1);
                        continue;
                    }

                    Volatile.Write(ref initialized, 0);
                    if (error is FrameSlotCapacityException)
                    {
                        throw new InsufficientMemoryException(
                            $"Insufficient memory for {error.Message} at {imagePlan.SourceWidth}x{imagePlan.SourceHeight} " +
                            $"→ {imagePlan.Layout.Width}x{imagePlan.Layout.Height}.", error);
                    }

                    throw;
                }
            }
        }

        internal void Enqueue(StandardFrameUpload source, ID2D1Bitmap1? bitmap,
            long sequence, long repeat, IWriterPipelineStageObserver? observer)
        {
            if (repeat == 0)
            {
                if (bitmap is not null)
                {
                    ValidateSource(bitmap);
                }

                workers!.ThrowIfFaulted();
                return;
            }

            workers!.ThrowIfFaulted();
            long generation = checked(sequence + 1);
            var frame = bitmap is null ? gpuPool!.Upload(source, generation, observer)
                : Acquire(bitmap, generation, observer);
            workers.Enqueue(new(frame, observer), sequence, repeat);
        }

        internal PackedFramePool TakePackedFrames() => Interlocked.Exchange(ref packed, null)
            ?? throw new InvalidOperationException("Writer packed buffers are unavailable.");

        internal WriterRgbFramePool.Frame Acquire(ID2D1Bitmap1 bitmap, long generation, IWriterPipelineStageObserver? timing)
        {
            EnsureInitialized();
            return gpuPool!.CopyFrom(bitmap, generation, timing);
        }

        internal void ValidateSource(ID2D1Bitmap1 bitmap)
        {
            EnsureInitialized();
            gpuPool!.ValidateSource(bitmap);
        }

        internal void Submit(WriterRgbFramePool.Frame frame, long sequence, IWriterPipelineStageObserver? timing)
        {
            try
            {
                gpuPool!.Submit(frame, timing, (context, view, _) => gpuProcessor!.Submit(context, view, sequence, timing));
            }
            catch
            {
                if (gpuProcessor!.IsQuarantined)
                {
                    frame.Quarantine();
                }

                throw;
            }
        }

        internal void Read(long sequence, byte[] destination, CancellationToken token, IWriterPipelineStageObserver? timing)
            => gpuProcessor!.Read(sequence, destination, token, timing);

        internal void Quarantine(WriterRgbFramePool.Frame frame)
        {
            frame.Quarantine();
            gpuProcessor!.Quarantine();
        }

        private void EnsureInitialized()
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (!IsInitialized)
            {
                throw new InvalidOperationException("Writer output route is not initialized.");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            var failures = new List<Exception>();
            ReleaseResources(failures);
            if (failures.Count != 0)
            {
                throw new AggregateException("Writer output route cleanup failed.", failures);
            }
        }

        private void ReleaseResources(List<Exception> failures)
        {
            TryCleanup(() => direct?.Dispose(), failures);
            direct = null;
            TryCleanup(() => packed?.Dispose(), failures);
            packed = null;
            TryCleanup(() => gpuProcessor?.Dispose(), failures);
            gpuProcessor = null;
            var retiringPool = gpuPool;
            TryCleanup(() => retiringPool?.Dispose(), failures);
            gpuPool = null;
            if (retiringPool is not null && (retiringPool.QuarantinedCount != 0 || retiringPool.CleanupFailureCount != 0))
            {
                failures.Add(new InvalidOperationException("Writer GPU retirement is unproven; isolated allocations remain retained."));
            }
        }

        private static void TryCleanup(Action cleanup, List<Exception> failures)
        {
            try
            {
                cleanup();
            }
            catch (Exception ex) { failures.Add(ex); }
        }
    }

    /// <summary>経路の初期化試験でのみ、失敗を注入するために使います。</summary>
    internal static class WriterOutputRouteInitializationTestHooks
    {
        private static readonly AsyncLocal<string?> FailureStage = new();

        internal static IDisposable Configure(string failureStage)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(failureStage);
            if (FailureStage.Value is not null)
            {
                throw new InvalidOperationException("Writer output route initialization hooks are already configured.");
            }

            FailureStage.Value = failureStage;
            return new Scope();
        }

        internal static void Inject(string stage)
        {
            if (string.Equals(FailureStage.Value, stage, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("injected-route-initialization-failure:" + stage);
            }
        }

        private sealed class Scope : IDisposable
        {
            private int disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    FailureStage.Value = null;
                }
            }
        }
    }
}
