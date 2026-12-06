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
        private void ConfirmCopyCompletionLocked()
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
                pending.WaitForCompletion(timeout);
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
        public void Dispose()
        {
            IDecodedGpuInput? held;
            lock (gate)
            {
                if (disposed)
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
    }
}
