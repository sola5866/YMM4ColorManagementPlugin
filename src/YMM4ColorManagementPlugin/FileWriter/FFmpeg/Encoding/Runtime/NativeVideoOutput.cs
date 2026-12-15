using System.Collections.Concurrent;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Completion;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime
{
    internal readonly record struct NativeVideoDevice(ID3D11Device Device, GpuCompletionQueue Queue,
        WriterMemoryServices Memory, FrameMemoryBudget? Budget, int InputDepth);

    /// <summary>提出した面は、同じジョブの完了点を確認してからエンコーダーへ渡します。</summary>
    internal sealed class NativeVideoOutput : IDisposable
    {
        private static readonly ConcurrentBag<NativeVideoOutput> isolated = [];
        private readonly INativeVideoEncoder encoder;
        private readonly NativeTexturePackingStage packing;
        private readonly GpuCompletionPoint completion;
        private readonly IResourceMemoryAllocation reservation;
        private NativeTextureTarget? target;
        private bool pending, ready, disposed;

        private NativeVideoOutput(INativeVideoEncoder encoder, NativeTexturePackingStage packing,
            GpuCompletionPoint completion, IResourceMemoryAllocation reservation)
        {
            this.encoder = encoder;
            this.packing = packing;
            this.completion = completion;
            this.reservation = reservation;
        }

        internal static NativeVideoOutput? TryCreate(NativeVideoFactory factory, NativeVideoDevice source,
            VideoEncodingRoutePlan candidate, ResolvedEncodingPlan plan, string path, CancellationToken token,
            WriterPipelineMetrics? metrics = null)
        {
            token.ThrowIfCancellationRequested();
            if (!candidate.IsNative)
            {
                return null;
            }

            var device = source.Device;
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            var description = adapter.Description;
            var identity = new GpuAdapterIdentity(description.VendorId, description.DeviceId);
            var estimate = VideoEncodingRouteResolver.EstimateReservation(plan, source.Budget, source.InputDepth);
            metrics?.NativeAdapter = $"{description.Description} ({description.VendorId:X4}:{description.DeviceId:X4})";

            var capabilities = new NativeEncodingCapabilities(true,
                source.Queue.IsDevice(device), identity.Vendor == GpuVendor.Microsoft,
                GpuOutputRuntimeCapabilities.SupportsP010(device), estimate.SufficientMemory);
            var route = VideoEncodingRouteResolver.ResolveDevice(candidate, capabilities);
            if (!route.IsNative || identity.Vendor != estimate.Vendor)
            {
                RecordDecision(metrics, route.IsNative ? "gpu-vendor" : route.Reason);
                return null;
            }

            var runtime = factory.Verify(plan.Configuration.FfmpegPath);
            metrics?.NativeRuntime = runtime;
            if (!runtime.Compatible)
            {
                RecordDecision(metrics, runtime.Reason);
                return null;
            }

            IResourceMemoryAllocation? allocation = null;
            NativeTexturePackingStage? stage = null;
            GpuCompletionPoint? point = null;
            NativeVideoOutput? output = null;
            string operation = "gpu-initialization";
            try
            {
                allocation = source.Memory.Reserve(estimate.Bytes, 0, estimate.Name);
                stage = new(device, ResolvedOutputLayout.Resolve(plan));
                point = source.Queue.CreatePoint();
                operation = "encoder-initialization";
                var backend = factory.Open(device, plan, path, estimate.SurfaceLimit);
                output = new(backend, stage, point, allocation);
                metrics?.NativeInputCapability = backend.InputCapability;
                operation = "first-acquire";
                output.Acquire(token);
                token.ThrowIfCancellationRequested();
                allocation.Commit();
                RecordDecision(metrics, route.Reason);
                return output;
            }
            catch (Exception error)
            {
                RecordDecision(metrics, error is NativeInputNotSupportedException capability ? capability.Operation : operation,
                    error.Message);
                var failures = new List<Exception> { error };
                void Attempt(Action cleanup)
                {
                    try
                    {
                        cleanup();
                    }
                    catch (Exception failure)
                    {
                        failures.Add(failure);
                    }
                }

                // 初回受理前に限り、使用済みの資源を回収できた場合だけ stdin に切り替える。
                if (output is not null)
                {
                    Attempt(output.Dispose);
                    if (output.IsQuarantined && metrics is not null)
                    {
                        metrics.NativeInitQuarantined = true;
                    }
                }
                else
                {
                    Attempt(() => point?.Dispose());
                    Attempt(() => stage?.Dispose());
                    Attempt(() => allocation?.Dispose());
                }

                Attempt(source.Queue.CheckDevice);
                if (failures.Count > 1)
                {
                    RecordDecision(metrics, "native-rollback", string.Join(" | ", failures.Select(failure => failure.Message)));
                    throw new AggregateException("Direct video initialization and rollback failed.", failures);
                }
                if (!CanFallback(error))
                {
                    throw;
                }

                token.ThrowIfCancellationRequested();
                Attempt(() => File.Delete(path));
                if (failures.Count > 1)
                {
                    RecordDecision(metrics, "native-rollback", string.Join(" | ", failures.Select(failure => failure.Message)));
                    throw new AggregateException("Direct video initialization and temporary output removal failed.", failures);
                }

                return null;
            }
        }

        private static bool CanFallback(Exception error) => error is OutOfMemoryException or NotSupportedException
            // E_INVALIDARG、E_OUTOFMEMORY、DXGI_ERROR_UNSUPPORTED。デバイス喪失や未知の HRESULT は失敗扱い。
            || error is SharpGenException { HResult: unchecked((int)0x80070057) or unchecked((int)0x8007000e) or unchecked((int)0x887a0004) };

        private static void RecordDecision(WriterPipelineMetrics? metrics, string reason, string? detail = null)
        {
            if (metrics is not null)
            {
                metrics.NativeDecision = reason;
                metrics.NativeDetail = detail;
            }
        }

        internal void Acquire(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            token.ThrowIfCancellationRequested();
            target ??= encoder.Acquire(token);
        }

        internal void Dispatch(ID3D11DeviceContext context, ID3D11ShaderResourceView view, long sequence,
            GpuOutputTimer? timer = null)
        {
            if (pending || ready || target is not { } surface)
            {
                throw new InvalidOperationException("Missing or busy native frame.");
            }

            pending = true;
            packing.Dispatch(context, view, surface.Luma, surface.Chroma);
            timer?.End(context);
            completion.Signal(checked(sequence + 1), sequence);
        }

        internal void WaitForPacking()
        {
            if (!pending)
            {
                throw new InvalidOperationException("No submitted native frame.");
            }

            // 取消でも投入済み命令の完了を先に証明してから送信を取りやめる。
            completion.Wait(CancellationToken.None);
            pending = false;
            ready = true;
        }

        internal long Frames { get; private set; }
        internal long? AcceptedFrames => encoder.AcceptedFrames;
        internal bool IsComplete { get; private set; }

        internal void Send(CancellationToken token)
        {
            if (!ready)
            {
                WaitForPacking();
            }

            token.ThrowIfCancellationRequested();
            encoder.Send(Frames, token);
            Frames++;
            ready = false;
            target = null;
        }

        internal void Complete(CancellationToken token)
        {
            encoder.Complete(token);
            IsComplete = true;
        }

        internal bool Pending => pending;
        internal bool IsQuarantined { get; private set; }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (pending)
            {
                IsQuarantined = true;
                isolated.Add(this);
                try
                {
                    completion.Quarantine();
                    reservation.Isolate();
                }
                finally
                {
                    encoder.AbortOutput();
                }
                return;
            }

            try
            {
                encoder.Dispose();
            }
            catch (NativeSurfacesInUseException)
            {
                IsQuarantined = true;
                isolated.Add(this);
                reservation.Isolate();
                throw;
            }
            finally
            {
                try { completion.Dispose(); }
                finally
                {
                    try { packing.Dispose(); }
                    finally
                    {
                        if (!IsQuarantined)
                        {
                            reservation.Dispose();
                        }
                    }
                }
            }
        }
    }
}
