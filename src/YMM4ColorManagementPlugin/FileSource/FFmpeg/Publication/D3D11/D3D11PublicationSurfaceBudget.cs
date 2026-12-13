using YMM4ColorManagementPlugin.FileSource.FFmpeg.Diagnostics;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal sealed class D3D11PublicationBusyException()
        : InvalidOperationException("Both video input FP32 publication surfaces are in use.");

    // 共有面の両側の参照を同じ予約に載せ、退役・隔離後も物理面を解放するまで枠を保持する。
    internal sealed class D3D11PublicationSurfaceBudget(long deviceGeneration)
    {
        private const int MaximumSurfaces = 2;
        private readonly object gate = new();
        private int reserved;
        private int live;
        private int peak;
        private long liveBytes;
        private long peakBytes;

        internal bool HasCapacity
        {
            get
            {
                lock (gate)
                {
                    return reserved < MaximumSurfaces;
                }
            }
        }

        internal Surface Reserve(int width, int height, string kind)
        {
            lock (gate)
            {
                if (reserved >= MaximumSurfaces)
                {
                    throw new D3D11PublicationBusyException();
                }

                var surface = new Surface(this, width, height, kind);
                reserved++;
                return surface;
            }
        }

        internal (int Live, int Peak, long LiveBytes, long PeakBytes) Capture()
        {
            lock (gate)
            {
                return (live, peak, liveBytes, peakBytes);
            }
        }

        private void ChangeAllocation(int width, int height, int delta, string surfaceKind)
        {
            live += delta;
            liveBytes += (long)width * height * 16 * delta;
            peak = Math.Max(peak, live);
            peakBytes = Math.Max(peakBytes, liveBytes);
            if (VideoInputRuntimeDiagnostics.IsEnabled)
            {
                VideoInputRuntimeDiagnostics.Write(new
                {
                    kind = "video-input-publication-physical-surfaces",
                    processId = Environment.ProcessId,
                    deviceGeneration,
                    surfaceKind,
                    width,
                    height,
                    delta,
                    live,
                    peak,
                    liveBytes,
                    peakBytes,
                });
            }
        }

        internal sealed class Surface(D3D11PublicationSurfaceBudget owner, int width, int height, string kind) : IDisposable
        {
            private bool allocated;
            private bool disposed;

            internal void Commit()
            {
                lock (owner.gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    if (allocated)
                    {
                        throw new InvalidOperationException("The FP32 surface reservation was already committed.");
                    }

                    allocated = true;
                    owner.ChangeAllocation(width, height, 1, kind);
                }
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (disposed)
                    {
                        return;
                    }

                    disposed = true;
                    owner.reserved--;
                    if (allocated)
                    {
                        owner.ChangeAllocation(width, height, -1, kind);
                    }
                }
            }
        }
    }
}
