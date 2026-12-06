using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;
using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // 復号ワーカーが完了を確認したコピーだけを所有する。
    // 先読み用のトークンは引き継がず、実際の要求に結び付けて使用する。
    internal sealed class FfmpegPrefetchedGpuInput : IQueuedDecodedGpuInput
    {
        private readonly object gate = new();
        private readonly CancellationTokenSource cancellation;
        private readonly CancellationToken token;
        private SharedFrame? completed;

        private FfmpegPrefetchedGpuInput(DecodedFrameSelection owned, CancellationToken token, IDisposable? reservation,
            CancellationToken creationCancellation, CancellationToken decoderShutdown)
        {
            var input = owned.GpuInput ?? throw new ArgumentException("A completed GPU frame is required.", nameof(owned));
            if (input is IQueuedDecodedGpuInput)
            {
                throw new ArgumentException("Speculative copies must finish before adoption.", nameof(owned));
            }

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
                return Require().Texture.Device.QueryInterface<ID3D11Device>();
            }
        }
        public IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity)
        {
            ArgumentNullException.ThrowIfNull(device);
            lock (gate)
            {
                using var actualDevice = Require().Texture.Device.QueryInterface<ID3D11Device>();
                if (actualDevice.NativePointer != device.NativePointer)
                {
                    throw new InvalidOperationException("The completed decoded input belongs to another device.");
                }

                return new Borrow(completed!);
            }
        }
        public void ConfirmCopyCompletion()
        {
            lock (gate)
            {
                _ = Require();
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
            public int Width => Input.Width;
            public int Height => Input.Height;
            public int Subresource => 0;
            public void Dispose() => Interlocked.Exchange(ref shared, null)?.Dispose();
        }
    }
}
