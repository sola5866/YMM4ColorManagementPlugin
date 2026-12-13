using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Gpu.D3D11
{
    // 発行済みのコピーと保持した AVFrame を、そのコピーの完了確認まで所有する。
    // キュー順序を保証する借用者はコピー先のネイティブ参照を別に保持する。
    internal sealed class FfmpegQueuedGpuInput : IQueuedDecodedGpuInput
    {
        private readonly object gate = new();
        private readonly object completionGate = new();
        private readonly FfmpegD3D11VaPendingCopy pending;
        private readonly CancellationTokenSource cancellation;
        private readonly CancellationToken token;
        private readonly Action<Exception> reportFailure;
        private readonly TimeSpan timeout;
        private IDecodedGpuInput? completed;
        private int references = 1;
        private int ownerReturned;
        private bool disposed;

        internal FfmpegQueuedGpuInput(FfmpegD3D11VaPendingCopy pending, int width, int height,
            TimeSpan timeout, DeferredGpuCopyRequest request)
        {
            this.pending = pending;
            Width = width;
            Height = height;
            this.timeout = timeout;
            reportFailure = request.ReportFailure;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(request.RequestCancellation, request.DecoderShutdown, request.CreationCancellation);
            token = cancellation.Token;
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
        public bool IsCancellationRequested => token.IsCancellationRequested;
        public ID3D11Texture2D Texture
        {
            get
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    return (completed ?? throw new InvalidOperationException("The decoder copy is not confirmed.")).Texture;
                }
            }
        }
        public ID3D11Device RetainProducerDevice()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return completed is null ? pending.RetainProducerDevice() : completed.Texture.Device.QueryInterface<ID3D11Device>();
            }
        }
        public IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity)
        {
            if (token.IsCancellationRequested)
            {
                ConfirmCopyCompletion();
                token.ThrowIfCancellationRequested();
            }
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (completed is not null)
                {
                    return ((FfmpegOwnedGpuInput)completed).Borrow();
                }

                if (pending.TryBorrowOnQueue(device, immediateContextIdentity, out var input))
                {
                    return input!;
                }
            }
            // キュー順序を保証できない場合は、完了を確認してから画像を公開する。
            ConfirmCopyCompletion();
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return ((FfmpegOwnedGpuInput)completed!).Borrow();
            }
        }
        public void ConfirmCopyCompletion()
        {
            lock (completionGate)
            {
                ConfirmCopyCompletionLocked();
            }
        }

        public void ConfirmCopyCompletionAfterConversion(DecodedCopyFenceProof completed)
        {
            lock (completionGate)
            {
                ConfirmCopyCompletionLocked(completed);
            }
        }

        private void ConfirmCopyCompletionLocked(DecodedCopyFenceProof proof = default)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (completed is not null)
                {
                    return;
                }
            }
            try
            {
                if (!pending.TryConfirmCopyAfterConversion(proof))
                {
                    pending.WaitForCompletion(timeout);
                }
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (completed is null)
                    {
                        var bytes = pending.CopiedByteCount;
                        completed = pending.TakeCompletedTexture();
                        FfmpegD3D11VaSurfaceCopier.RecordCompletedCopy(bytes);
                    }
                }
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    if (disposed)
                    {
                        throw;
                    }
                }
                var failure = new FfmpegD3D11VaCopyException("The deferred D3D11VA copy completion could not be confirmed.", error);
                reportFailure(failure);
                throw failure;
            }
        }
        public void ThrowIfCancellationRequested() => token.ThrowIfCancellationRequested();

        public IQueuedDecodedGpuInput RetainForCompletion()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                var retained = new CompletionBorrow(this);
                references++;
                return retained;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref ownerReturned, 1) == 0)
            {
                Release();
            }
        }

        private void Release()
        {
            IDecodedGpuInput? held;
            lock (gate)
            {
                if (--references != 0)
                {
                    return;
                }

                disposed = true;
                held = completed;
                completed = null;
            }
            try
            {
                pending.Dispose();
            }
            finally { try { held?.Dispose(); } finally { cancellation.Dispose(); } }
        }

        // 復号結果の返却後も、現在の変換とコピーの完了を確認できるように所有参照を保持する。
        private sealed class CompletionBorrow(FfmpegQueuedGpuInput owner) : IQueuedDecodedGpuInput
        {
            private FfmpegQueuedGpuInput? owned = owner;
            private FfmpegQueuedGpuInput Input => owned ?? throw new ObjectDisposedException(nameof(CompletionBorrow));
            public int Width => Input.Width;
            public int Height => Input.Height;
            public int Subresource => Input.Subresource;
            public ID3D11Texture2D Texture => Input.Texture;
            public bool IsCancellationRequested => Input.IsCancellationRequested;
            public ID3D11Device RetainProducerDevice() => Input.RetainProducerDevice();
            public IDecodedGpuInput BorrowForSubmission(ID3D11Device device, nint immediateContextIdentity) =>
                Input.BorrowForSubmission(device, immediateContextIdentity);
            public void ConfirmCopyCompletion() => Input.ConfirmCopyCompletion();
            public void ConfirmCopyCompletionAfterConversion(DecodedCopyFenceProof completed) =>
                Input.ConfirmCopyCompletionAfterConversion(completed);
            public IQueuedDecodedGpuInput RetainForCompletion() => Input.RetainForCompletion();
            public void ThrowIfCancellationRequested() => Input.ThrowIfCancellationRequested();
            public void Dispose() => Interlocked.Exchange(ref owned, null)?.Release();
        }
    }
}
