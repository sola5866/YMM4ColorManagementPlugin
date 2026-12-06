// Canonicalフレームの公開候補と実行経路を表す。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts
{
    internal enum CanonicalExecutionBackend
    {
        GpuCanonical = 2,
    }

    internal enum CanonicalNativeResourceKind
    {
        Direct2DBitmap = 1,
    }

    internal enum CanonicalNativeSynchronization
    {
        SameDeviceSynchronous = 1,
    }

    internal sealed record CanonicalNativeResourceSnapshot(
        CanonicalNativeResourceKind Kind,
        long ResourceIdentity,
        CanonicalNativeSynchronization Synchronization,
        bool ProducerCompleted,
        long AdapterLuid = 0,
        long DeviceGeneration = 0,
        long ResourceGeneration = 0,
        int Subresource = 0,
        long FrameSequence = 0,
        long PublicationDevice = 0,
        long PublicationQueue = 0);

    internal sealed class SourceRgbPublicationCandidate : IDisposable
    {
        private readonly Action release;
        private readonly Action? localGraphDisconnected;
        private Action? connectOutput;
        private Action? commitOutput;
        private Action? rollbackOutput;
        private IDisposable? outputConnectionLifetime;
        private int releaseOwnership;
        private int localGraphOwnership;
        private int connectionBound;
        private int disposed;

        internal SourceRgbPublicationCandidate(
            object resource,
            int width,
            int height,
            CanonicalExecutionBackend backend,
            string providerId,
            string selectionReason,
            CanonicalNativeResourceSnapshot nativeResource,
            Action release,
            Action? localGraphDisconnected = null)
        {
            Resource = resource ?? throw new ArgumentNullException(nameof(resource));
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
            ArgumentException.ThrowIfNullOrWhiteSpace(selectionReason);
            ArgumentNullException.ThrowIfNull(nativeResource);
            ArgumentNullException.ThrowIfNull(release);
            this.release = release;
            this.localGraphDisconnected = localGraphDisconnected;
            Width = width;
            Height = height;
            Backend = backend;
            ProviderId = providerId;
            SelectionReason = selectionReason;
            NativeResource = nativeResource;
        }

        internal object Resource
        {
            get;
        }
        internal int Width
        {
            get;
        }
        internal int Height
        {
            get;
        }
        internal CanonicalExecutionBackend Backend
        {
            get;
        }
        internal string ProviderId
        {
            get;
        }
        internal string SelectionReason
        {
            get;
        }
        internal CanonicalNativeResourceSnapshot NativeResource
        {
            get;
        }

        internal void BindOutputConnection(
            Action connect,
            Action commit,
            Action rollback,
            IDisposable lifetime)
        {
            ArgumentNullException.ThrowIfNull(connect);
            ArgumentNullException.ThrowIfNull(commit);
            ArgumentNullException.ThrowIfNull(rollback);
            ArgumentNullException.ThrowIfNull(lifetime);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Interlocked.Exchange(ref connectionBound, 1) != 0)
            {
                throw new InvalidOperationException("The publication candidate already has an output connection.");
            }

            connectOutput = connect;
            commitOutput = commit;
            rollbackOutput = rollback;
            outputConnectionLifetime = lifetime;
        }

        internal void ConnectOutput()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            (connectOutput ?? throw new InvalidOperationException("The output connection is not bound."))();
        }

        internal void RollbackOutput()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            (rollbackOutput ?? throw new InvalidOperationException("The output connection is not bound."))();
        }

        internal void CommitOutput()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            (commitOutput ?? throw new InvalidOperationException("The output connection is not bound."))();
        }

        internal Action? TakeLocalGraphDisconnectOwnership()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (localGraphDisconnected is null)
            {
                return null;
            }

            if (Interlocked.CompareExchange(ref localGraphOwnership, 1, 0) != 0)
            {
                throw new InvalidOperationException("The local graph retirement ownership is unavailable.");
            }

            return ReleaseTransferredLocalGraph;
        }

        internal Action TakeReleaseOwnership()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            if (Interlocked.CompareExchange(ref releaseOwnership, 1, 0) != 0)
            {
                throw new InvalidOperationException("The candidate release ownership is unavailable.");
            }

            return ReleaseTransferredResource;
        }

        private void ReleaseTransferredResource()
        {
            if (Interlocked.CompareExchange(ref releaseOwnership, 2, 1) == 1)
            {
                release();
            }
        }

        private void ReleaseTransferredLocalGraph()
        {
            if (Interlocked.CompareExchange(ref localGraphOwnership, 2, 1) == 1)
            {
                localGraphDisconnected!();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            try
            {
                Interlocked.Exchange(ref outputConnectionLifetime, null)?.Dispose();
            }
            finally
            {
                try
                {
                    if (Interlocked.CompareExchange(ref localGraphOwnership, 2, 0) == 0)
                    {
                        localGraphDisconnected?.Invoke();
                    }
                }
                finally
                {
                    if (Interlocked.CompareExchange(ref releaseOwnership, 2, 0) == 0)
                    {
                        release();
                    }
                }
            }
        }
    }
}
