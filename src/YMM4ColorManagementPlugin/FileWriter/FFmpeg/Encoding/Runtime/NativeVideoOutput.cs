using System.Collections.Concurrent;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.DXGI;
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
            GpuCompletionPoint completion, IResourceMemoryAllocation reservation, NativeTextureTarget first)
        {
            this.encoder = encoder;
            this.packing = packing;
            this.completion = completion;
            this.reservation = reservation;
            target = first;
        }

        internal static NativeVideoOutput? TryCreate(NativeVideoFactory factory, NativeVideoDevice source,
            VideoEncodingRoutePlan candidate, ResolvedEncodingPlan plan, string path, bool fastStart, CancellationToken token)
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
            // 予約可能な上限。実際に NVENC が要求する並行面数と遅延は初期化時に別途照合する。
            int limit = plan.Configuration.BFrames switch
            {
                2 => 12,
                4 => 20,
                _ => plan.Encoder == "av1_nvenc" ? 24 : 16
            };
            long pixels = checked((long)plan.Layout.Width * plan.Layout.Height);
            // 個別面とは別に NVENC 内部用の余裕を確保。共通の入力と変換面はそれぞれの所有者が予約する。
            long bytes = checked(limit * pixels * 3 + (512L << 20));
            bool fits = source.Budget is { Uma: false } budget &&
                budget.Fits(checked(bytes + (source.InputDepth + 1) * pixels * 16), 0, 0);
            bool verified = fits && description.VendorId == 0x10DE && factory.Verify(plan.Configuration.FfmpegPath);
            var capabilities = new NativeEncodingCapabilities(verified,
                source.Queue.IsDevice(device), description.VendorId == 0x1414,
                GpuOutputRuntimeCapabilities.SupportsP010(device), fits);
            if (!VideoEncodingRouteResolver.ResolveDevice(candidate, capabilities).IsNative)
            {
                return null;
            }

            IResourceMemoryAllocation? allocation = null;
            INativeVideoEncoder? backend = null;
            NativeTexturePackingStage? stage = null;
            GpuCompletionPoint? point = null;
            try
            {
                allocation = source.Memory.Reserve(bytes, 0, "writer-nvenc-p010");
                stage = new(device, ResolvedOutputLayout.Resolve(plan));
                point = source.Queue.CreatePoint();
                backend = factory.Open(device, plan, path, fastStart, limit);
                var first = backend.Acquire(token);
                token.ThrowIfCancellationRequested();
                allocation.Commit();
                return new(backend, stage, point, allocation, first);
            }
            catch (Exception error)
            {
                // 初回受理前に限る。撤回に失敗した場合は stdin を起動しない。
                try { backend?.Dispose(); }
                finally
                {
                    try { point?.Dispose(); }
                    finally
                    {
                        try { stage?.Dispose(); }
                        finally { allocation?.Dispose(); }
                    }
                }

                source.Queue.CheckDevice();
                token.ThrowIfCancellationRequested();
                if (error is not (OutOfMemoryException or NotSupportedException or SharpGenException))
                {
                    throw;
                }

                File.Delete(path);
                return null;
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

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            if (pending)
            {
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

            try { encoder.Dispose(); }
            finally
            {
                try { completion.Dispose(); }
                finally
                {
                    try { packing.Dispose(); }
                    finally { reservation.Dispose(); }
                }
            }
        }
    }
}
