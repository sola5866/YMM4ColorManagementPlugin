using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    // 変換とコピーの所有者が、任意の RGB ストレージの使用量をここで共有する。
    // エフェクトの再利用は標準プロセッサーのグラフが管理する。ここに完了済みの出力は保存しない。
    internal static class DirectXStaticEffectOutputCache
    {
        internal sealed class Budget(int maximumOwners = 4, long maximumPixels = 16L * 1024 * 1024, long? maximumBytes = null)
        {
            private readonly object gate = new();
            private readonly long? byteLimit = maximumBytes;
            private readonly Dictionary<long, long> adapterBytes = [];
            private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int owners; private long pixels, bytes; private bool closed;
            internal int Owners
            {
                get
                {
                    lock (gate)
                    {
                        return owners;
                    }
                }
            }
            internal long Pixels
            {
                get
                {
                    lock (gate)
                    {
                        return pixels;
                    }
                }
            }
            internal long Bytes
            {
                get
                {
                    lock (gate)
                    {
                        return bytes;
                    }
                }
            }
            internal long ByteLimit => ByteLimitFor(null);
            internal long ByteLimitFor(IGpuResourceMemoryBudget? capacity) => byteLimit ?? capacity?.OptionalCacheBytes ?? 0;
            internal Task Completion => completion.Task;
            internal bool TryAcquire(long count, out Claim? claim)
                => TryAcquire(count, PixelFormat.Rgba16Float, out claim);
            internal bool TryAcquire(long count, PixelFormat format, out Claim? claim, IGpuResourceMemoryBudget? capacity = null)
            {
                claim = null;
                if (count <= 0 || format is not (PixelFormat.Rgba16Float or PixelFormat.Rgba32Float))
                {
                    return false;
                }

                var stride = format == PixelFormat.Rgba32Float ? 16 : 8;
                if (count > long.MaxValue / stride)
                {
                    return false;
                }

                var requestedBytes = count * stride;
                return TryAcquire(count, requestedBytes, out claim, capacity);
            }
            internal bool TryAcquireBytes(long requestedBytes, out Claim? claim, IGpuResourceMemoryBudget? capacity = null) => TryAcquire(0, requestedBytes, out claim, capacity);
            private bool TryAcquire(long count, long requestedBytes, out Claim? claim, IGpuResourceMemoryBudget? capacity = null)
            {
                claim = null;
                if (requestedBytes <= 0)
                {
                    return false;
                }

                lock (gate)
                {
                    var adapter = capacity?.AdapterLuid ?? 0;
                    var used = adapterBytes.GetValueOrDefault(adapter);
                    if (closed || owners >= maximumOwners || count > (capacity is null ? maximumPixels : long.MaxValue) - pixels || requestedBytes > ByteLimitFor(capacity) - used)
                    {
                        return false;
                    }

                    owners++;
                    pixels += count;
                    bytes += requestedBytes;
                    adapterBytes[adapter] = checked(used + requestedBytes);
                    claim = new(this, count, requestedBytes, capacity);
                    return true;
                }
            }
            internal void Close()
            {
                lock (gate)
                {
                    closed = true;
                    if (owners == 0)
                    {
                        completion.TrySetResult();
                    }
                }
            }
            internal sealed class Claim(Budget owner, long count, long bytes, IGpuResourceMemoryBudget? capacity)
            {
                private bool returned;
                private long chargedBytes = bytes;
                internal bool TryResize(long value)
                {
                    lock (owner.gate)
                    {
                        var adapter = capacity?.AdapterLuid ?? 0;
                        if (returned || owner.closed || value <= 0 || value > owner.ByteLimitFor(capacity) - owner.adapterBytes[adapter] + chargedBytes)
                        {
                            return false;
                        }

                        owner.bytes += value - chargedBytes;
                        owner.adapterBytes[adapter] += value - chargedBytes;
                        chargedBytes = value;
                        return true;
                    }
                }
                internal void Complete()
                {
                    lock (owner.gate)
                    {
                        if (returned)
                        {
                            return;
                        }

                        returned = true;
                        owner.owners--;
                        owner.pixels -= count;
                        owner.bytes -= chargedBytes;
                        owner.adapterBytes[capacity?.AdapterLuid ?? 0] -= chargedBytes;
                        if (owner.closed && owner.owners == 0)
                        {
                            owner.completion.TrySetResult();
                        }
                    }
                }
                internal void Fail(Exception error) => owner.completion.TrySetException(error);
            }
        }
    }
}
