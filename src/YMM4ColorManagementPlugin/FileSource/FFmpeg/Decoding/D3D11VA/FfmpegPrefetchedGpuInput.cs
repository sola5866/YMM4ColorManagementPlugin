using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Submission;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // 先読みのコピーを実際の表示要求に結び付ける。コピーが発行済みの場合は同じ GPU キューで順序を保証する。
    internal sealed class FfmpegPrefetchedGpuInput : IQueuedDecodedGpuInput
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cancellation;
        private readonly CancellationToken token;
        private SharedFrame? completed;

        private FfmpegPrefetchedGpuInput(DecodedFrameSelection owned, CancellationToken token, IDisposable? reservation,
            CancellationToken creationCancellation, CancellationToken decoderShutdown)
        {
            var input = owned.GpuInput ?? throw new ArgumentException("A GPU frame is required.", nameof(owned));

            Width = input.Width;
            Height = input.Height;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, creationCancellation, decoderShutdown);
            this.token = cancellation.Token;
            completed = new(owned, reservation);
        }

        // 成否にかかわらず選択結果の所有権を受け取る。
        internal static DecodedFrameSelection Adopt(DecodedFrameSelection owned, CancellationToken token, IDisposable? reservation = null,
            CancellationToken creationCancellation = default, CancellationToken decoderShutdown = default)
        {
            FfmpegPrefetchedGpuInput? input = null;
            try
            {
                token.ThrowIfCancellationRequested();
                creationCancellation.ThrowIfCancellationRequested();
                decoderShutdown.ThrowIfCancellationRequested();
                input = new(owned, token, reservation, creationCancellation, decoderShutdown);
                return DecodedFrameSelection.TakingGpu(input, owned.Storage, owned.ColorEvidence,
                    owned.Timing, owned.PresentationIndex);
            }
            catch
            {
                if (input is null)
                {
                    try
                    {
                        owned.Dispose();
                    }
                    finally { reservation?.Dispose(); }
                }
                else
                {
                    input.Dispose();
                }

                throw;
            }
        }

        public int Width
        {
            get;
        }
        public int Height
        {
            get;
        }
        public int Subresource => 0;
        public YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory.InputMemoryShare? PhysicalMemory
        {
            get
            {
                lock (gate)
                {
                    return Require().PhysicalMemory;
                }
            }
        }
        public bool IsCancellationRequested => token.IsCancellationRequested;
        private IDecodedGpuInput Require()
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(completed is null, this);
            return completed!.Input;
        }
        public ID3D11Texture2D Texture
        {
            get
            {
                lock (gate)
                {
                    return Require().Texture;
                }
            }
        }
        public ID3D11Device RetainProducerDevice()
        {
            lock (gate)
            {
                var input = Require();
                return input is IQueuedDecodedGpuInput queued
                    ? queued.RetainProducerDevice()
                    : input.Texture.Device.QueryInterface<ID3D11Device>();
            }
        }
        public IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity,
            ref D3D11CompletionBudget? budget, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(device);
            lock (gate)
            {
                var input = Require();
                if (input is IQueuedDecodedGpuInput queued)
                {
                    return queued.BorrowForSubmission(device, immediateContextIdentity, ref budget, cancellationToken);
                }
                using var actualDevice = input.Texture.Device.QueryInterface<ID3D11Device>();
                if (actualDevice.NativePointer != device.NativePointer)
                {
                    throw new InvalidOperationException("The completed decoded input belongs to another device.");
                }

                return new Borrow(completed!);
            }
        }
        public bool CanConfirmAfterConversion(DecodedCopyFenceProof proof)
        {
            lock (gate)
            {
                return Require() is IQueuedDecodedGpuInput queued && queued.CanConfirmAfterConversion(proof);
            }
        }

        public void ConfirmCopyCompletion()
        {
            lock (gate)
            {
                if (Require() is IQueuedDecodedGpuInput queued)
                {
                    queued.ConfirmCopyCompletion();
                }
            }
        }
        public void ConfirmCopyCompletionAfterConversion(DecodedCopyFenceProof completed,
            D3D11CompletionDeadline? deadline = null, CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                if (Require() is IQueuedDecodedGpuInput queued)
                {
                    queued.ConfirmCopyCompletionAfterConversion(completed, deadline, cancellationToken);
                }
            }
        }

        public IQueuedDecodedGpuInput? RetainForCompletion()
        {
            lock (gate)
            {
                return (Require() as IQueuedDecodedGpuInput)?.RetainForCompletion();
            }
        }
        public void ThrowIfCancellationRequested()
        {
            lock (gate)
            {
                _ = Require();
            }
        }
        public void Dispose()
        {
            SharedFrame? owned;
            lock (gate)
            {
                owned = completed;
                completed = null;
            }
            try
            {
                owned?.Dispose();
            }
            finally { cancellation.Dispose(); }
        }

        // 入力ソースを閉じた後も、独立した借用が残る間はメモリ予約を維持する。
        private sealed class SharedFrame(DecodedFrameSelection selection, IDisposable? reservation) : IDisposable
        {
            private int references = 1;
            internal IDecodedGpuInput Input => selection.GpuInput ?? throw new ObjectDisposedException(nameof(SharedFrame));
            internal void Retain() => Interlocked.Increment(ref references);
            public void Dispose()
            {
                if (Interlocked.Decrement(ref references) != 0)
                {
                    return;
                }

                try
                {
                    selection.Dispose();
                }
                finally { reservation?.Dispose(); }
            }
        }

        private sealed class Borrow : IDecodedGpuInput
        {
            private SharedFrame? shared;
            internal Borrow(SharedFrame shared)
            {
                shared.Retain();
                this.shared = shared;
            }
            private IDecodedGpuInput Input => (shared ?? throw new ObjectDisposedException(nameof(Borrow))).Input;
            public ID3D11Texture2D Texture => Input.Texture;
            public YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory.InputMemoryShare? PhysicalMemory => Input.PhysicalMemory;
            public DecodedGpuSurfaceViews? SurfaceViews => Input.SurfaceViews;
            public int Width => Input.Width;
            public int Height => Input.Height;
            public int Subresource => 0;
            public void Dispose() => Interlocked.Exchange(ref shared, null)?.Dispose();
        }
    }
}
