
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution
{
    /// <summary>ジョブの GPU フレームプールと出力処理器を所有します。</summary>
    internal sealed class WriterOutputRouteRuntime : IDisposable
    {
        private readonly ResolvedOutputImagePlan imagePlan;
        private readonly GpuOutputSupportDecision gpuSupport;
        private readonly int queueDepth;
        private readonly CancellationToken cancellation;
        private WriterRgbFramePool? gpuPool;
        private GpuOutputProcessor? gpuProcessor;
        private int initialized, disposed;

        internal WriterOutputRouteRuntime(ResolvedOutputImagePlan imagePlan, GpuOutputSupportDecision gpuSupport,
            int queueDepth, CancellationToken cancellation)
        {
            this.imagePlan = imagePlan ?? throw new ArgumentNullException(nameof(imagePlan));
            this.gpuSupport = gpuSupport ?? throw new ArgumentNullException(nameof(gpuSupport));
            if (queueDepth is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(queueDepth));
            }

            WriterOutputPipelineSelection.Resolve(gpuSupport.IsSupported, gpuSupport.Stage, gpuSupport.ReasonCode);
            this.queueDepth = queueDepth;
            this.cancellation = cancellation;
        }

        internal long AdapterLuid => gpuPool?.AdapterLuid ?? 0;
        internal bool IsInitialized => Volatile.Read(ref initialized) != 0;
        internal int GpuAvailableCount => gpuPool?.AvailableCount ?? 0;
        internal int GpuQuarantinedCount => gpuPool?.QuarantinedCount ?? 0;
        internal int GpuCleanupFailureCount => gpuPool?.CleanupFailureCount ?? 0;
        internal long SubmittedGpuCommandCount => gpuPool?.SubmittedCopyCount ?? 0;

        internal void Initialize(Vortice.Direct2D1.ID2D1Bitmap1 bitmap, long deviceGeneration, Func<Vortice.Direct3D11.ID3D11Device, int, int, object[]>? colorFactory, Func<Vortice.Direct3D11.ID3D11Device, object[]>? memoryFactory)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (Interlocked.CompareExchange(ref initialized, 1, 0) != 0)
            {
                return;
            }

            try
            {
                gpuPool = WriterRgbFramePool.Create(bitmap, deviceGeneration, queueDepth, cancellation, memoryFactory);
                colorFactory ??= (device, width, height) => new StandardSdrColorBackend(device, width, height, imagePlan.ColorTransform, gpuPool.Memory).Export();
                gpuProcessor = GpuOutputPipelineFactory.Create(gpuPool.Device, imagePlan, gpuSupport, colorFactory, gpuPool.Memory);
                WriterOutputRouteInitializationTestHooks.Inject("after-gpu-route");
            }
            catch (Exception error)
            {
                var failures = new List<Exception> { error };
                TryCleanup(() => gpuProcessor?.Dispose(), failures);
                gpuProcessor = null;
                TryCleanup(() => gpuPool?.Dispose(), failures);
                gpuPool = null;
                Volatile.Write(ref initialized, 0);
                if (failures.Count != 1)
                {
                    throw new AggregateException("Writer output route initialization and rollback failed.", failures);
                }

                throw;
            }
        }

        internal WriterRgbFramePool.Frame Acquire(Vortice.Direct2D1.ID2D1Bitmap1 bitmap, long generation, long deviceGeneration, IWriterPipelineStageObserver? timing, Action abandon)
        {
            EnsureInitialized();
            return gpuPool!.CopyFrom(bitmap, generation, deviceGeneration, timing, abandon);
        }

        internal byte[] Process(WriterRgbFramePool.Frame gpuFrame, IWriterPipelineStageObserver? timing)
        {
            EnsureInitialized();
            ArgumentNullException.ThrowIfNull(gpuFrame);
            try
            {
                return gpuPool!.UseFrame(gpuFrame, (context, view, token) => gpuProcessor!.Process(context, view, token, timing));
            }
            catch { gpuFrame.Quarantine(); throw; }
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
            TryCleanup(() => gpuProcessor?.Dispose(), failures);
            gpuProcessor = null;
            var retiringPool = gpuPool;
            TryCleanup(() => retiringPool?.Dispose(), failures);
            gpuPool = null;
            if (retiringPool is not null && (retiringPool.QuarantinedCount != 0 || retiringPool.CleanupFailureCount != 0))
            {
                failures.Add(new InvalidOperationException("Writer GPU retirement is unproven; isolated allocations remain retained."));
            }

            if (failures.Count != 0)
            {
                throw new AggregateException("Writer output route cleanup failed.", failures);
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
