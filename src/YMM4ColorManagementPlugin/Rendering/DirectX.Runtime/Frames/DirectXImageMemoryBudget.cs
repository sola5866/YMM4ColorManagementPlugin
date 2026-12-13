using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    // 一つの画像入力接続がこの使用量を管理する。トークンは画素の実ストレージを計上し、
    // COM ラッパーやメタデータの借用は計上しない。通常の破棄では容量を戻す。
    // 隔離の場合は容量を戻さない。使用中には公開フレームと、処理完了を待つ利用者を含める。
    // 同時に開く画像ソース数は YMM4 が決め、資源確保の可否はバイト数で判定する。
    // sourceSlots は、使用中または隔離中の素材画素の件数を報告するために使う。
    internal sealed class DirectXImageMemoryBudget
    {
        private readonly object gate = new();
        private long gpu, cpu, isolated, peakGpu, peakCpu;
        private int sourceSlots;
        internal readonly record struct Snapshot(long GpuBytes, long CpuBytes, long CacheBytes, long IsolatedBytes, int SourceSlots, long PeakGpuBytes, long PeakCpuBytes);
        internal Snapshot Capture()
        {
            lock (gate)
            {
                return new(gpu, cpu, 0, isolated, sourceSlots, peakGpu, peakCpu);
            }
        }
        internal Hold Allocate(long gpuBytes, long cpuBytes, bool source = false, YMM4ColorManagementPlugin.PluginApi.Color.IGpuResourceMemoryBudget? capacity = null)
            => AllocateCore(gpuBytes, cpuBytes, source, capacity);
        private Hold AllocateCore(long gpuBytes, long cpuBytes, bool source, YMM4ColorManagementPlugin.PluginApi.Color.IGpuResourceMemoryBudget? capacity)
        {
            if (gpuBytes < 0 || cpuBytes < 0)
            {
                throw new ArgumentOutOfRangeException();
            }

            lock (gate)
            {
                YMM4ColorManagementPlugin.PluginApi.Color.IResourceMemoryAllocation? gpuClaim = null, cpuClaim = null;
                try
                {
                    gpuClaim = capacity is null || gpuBytes == 0 ? null : capacity.Reserve(gpuBytes, 0, "image-storage");
                    cpuClaim = capacity is null || cpuBytes == 0 ? null : capacity.Cpu.Reserve(cpuBytes, "image-storage");
                }
                catch { gpuClaim?.Dispose(); cpuClaim?.Dispose(); throw; }
                var token = new Allocation(this, gpuBytes, cpuBytes, source, gpuClaim, cpuClaim) { Active = 1 };
                gpu = checked(gpu + gpuBytes);
                cpu = checked(cpu + cpuBytes);
                if (source)
                {
                    sourceSlots++;
                }

                peakGpu = Math.Max(peakGpu, gpu);
                peakCpu = Math.Max(peakCpu, cpu);
                return new(token);
            }
        }
        internal sealed class Allocation(DirectXImageMemoryBudget owner, long gpuBytes, long cpuBytes, bool source,
            YMM4ColorManagementPlugin.PluginApi.Color.IResourceMemoryAllocation? gpuClaim,
            YMM4ColorManagementPlugin.PluginApi.Color.IResourceMemoryAllocation? cpuClaim)
        {
            internal int Active;
            private bool isolated, released;
            internal bool Isolated
            {
                get
                {
                    lock (owner.gate)
                    {
                        return isolated;
                    }
                }
            }
            private bool committed;
            internal void CommitPhysical()
            {
                lock (owner.gate)
                {
                    if (committed)
                    {
                        return;
                    }

                    gpuClaim?.Commit();
                    cpuClaim?.Commit();
                    committed = true;
                }
            }
            internal long Bytes => gpuBytes + cpuBytes;
            internal Hold RetainActive()
            {
                lock (owner.gate)
                {
                    if (released || isolated)
                    {
                        throw new ObjectDisposedException(nameof(Allocation));
                    }

                    if (source && Active == 0)
                    {
                        owner.sourceSlots++;
                    }

                    Active++;
                    return new(this);
                }
            }
            internal void Isolate()
            {
                lock (owner.gate)
                {
                    if (released || isolated)
                    {
                        return;
                    }

                    isolated = true;
                    owner.isolated += Bytes;
                    gpuClaim?.Isolate();
                    cpuClaim?.Isolate();
                    // メタデータの参照がなくなった後も、完了を確認できないストレージを計上する。
                    if (source && Active == 0)
                    {
                        owner.sourceSlots++;
                    }
                }
            }
            internal void Release()
            {
                lock (owner.gate)
                {
                    if (--Active < 0)
                    {
                        throw new InvalidOperationException("image-memory-double-release");
                    }

                    if (Active == 0 && source && !isolated)
                    {
                        owner.sourceSlots--;
                    }

                    if (Active == 0 && !isolated && !released)
                    {
                        released = true;
                        owner.gpu -= gpuBytes;
                        owner.cpu -= cpuBytes;
                        gpuClaim?.Dispose();
                        cpuClaim?.Dispose();
                    }
                }
            }
        }
        internal sealed class Hold(Allocation token) : IDisposable
        {
            private int disposed;
            internal Allocation Token => token;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    token.Release();
                }
            }
        }
    }
}
