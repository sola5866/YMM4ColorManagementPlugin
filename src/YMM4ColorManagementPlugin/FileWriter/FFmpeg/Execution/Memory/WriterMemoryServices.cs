using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using System.Collections.Concurrent;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Memory
{
    internal interface IResourceMemoryAllocation : IDisposable
    {
        void Commit();
        void Isolate();
    }

    // セッションの容量を管理する。容量の確保とフレームを借用してアクセスする権限は別に扱う。
    internal sealed class WriterMemoryServices
    {
        private readonly Lock gate = new();
        private long gpuBytes, cpuBytes;
        internal Func<long, string, IResourceMemoryAllocation>? ReserveForTests { get; init; }

        internal IResourceMemoryAllocation Reserve(long local, long staging, string purpose)
            => Reserve(checked(local + staging), purpose, gpu: true);

        internal IResourceMemoryAllocation ReserveCpu(long bytes, string purpose)
            => Reserve(bytes, purpose, gpu: false);

        private IResourceMemoryAllocation Reserve(long bytes, string purpose, bool gpu)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(bytes);
            if (ReserveForTests is not null)
            {
                return ReserveForTests(bytes, purpose);
            }

            var lease = new Lease(this, bytes, gpu);
            lock (gate)
            {
                ref var used = ref (gpu ? ref gpuBytes : ref cpuBytes);
                used = checked(used + bytes);
            }

            return lease;
        }

        private sealed class Lease(WriterMemoryServices owner, long bytes, bool gpu) : IResourceMemoryAllocation
        {
            private bool isolated, disposed;
            public void Commit() { }
            public void Isolate()
            {
                lock (owner.gate)
                {
                    isolated = true;
                }
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    if (disposed || isolated)
                    {
                        return;
                    }

                    disposed = true;
                    ref var used = ref (gpu ? ref owner.gpuBytes : ref owner.cpuBytes);
                    used -= bytes;
                }
            }
        }

        private static readonly ConditionalWeakTable<byte[], ArrayClaim> arrays = new();
        // 送信中の配列は I/O が最後の参照を手放すまで予約を保つ。未送信・返却済みの配列は即時に戻せる。
        private sealed class ArrayClaim(IResourceMemoryAllocation claim) : IDisposable
        {
            public void Dispose()
            {
                GC.SuppressFinalize(this);
                claim.Dispose();
            }

            ~ArrayClaim()
            {
                try { claim.Dispose(); }
                catch (Exception) { /* 終了したジョブの解放失敗でホストを停止させない。 */ }
            }
        }

        internal byte[] AllocateBytes(int length, string purpose)
        {
            var reservation = ReserveCpu(length, purpose);
            try
            {
                byte[] bytes;
                try
                {
                    bytes = new byte[length];
                }
                catch (OutOfMemoryException error)
                {
                    // 要求サイズの配列そのものが取得できなかった場合だけ、容量不足と分類する。
                    throw new InsufficientMemoryException(purpose, error);
                }

                reservation.Commit();
                arrays.Add(bytes, new(reservation));
                return bytes;
            }
            catch (Exception error)
            {
                try { reservation.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
        }

        internal static void ReleaseArray(byte[] bytes)
        {
            if (arrays.TryGetValue(bytes, out var claim) && arrays.Remove(bytes))
            {
                claim.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            internal uint Length, Load;
            internal ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

        private static FrameMemoryBudget? ObserveSystemMemory()
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref status))
            {
                return null;
            }

            // CPU はホストの予算と同じ比率で見積もる。UMA でも収まるよう全資源を一度ずつ数える。
            ulong cpu = Math.Min(status.TotalPhysical / 8, Math.Min(status.AvailablePhysical, status.AvailableCommit) / 4);
            return FrameMemoryBudget.SystemMemoryOnly((long)cpu);
        }

        internal static FrameMemoryBudget? ObserveBudget(ID3D11Device device)
        {
            var system = ObserveSystemMemory();
            try
            {
                using var dxgi = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgi.GetAdapter();
                using var modern = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
                var options = new FeatureDataD3D11Options2();
                if (modern is null || !device.CheckFeatureSupport(Vortice.Direct3D11.Feature.D3D11Options2, ref options))
                {
                    device.DeviceRemovedReason.CheckError();
                    return system;
                }

                var local = modern.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                var nonLocal = modern.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                bool uma = options.UnifiedMemoryArchitecture;
                if (local.Budget == 0 || !uma && nonLocal.Budget == 0)
                {
                    return system;
                }

                return new(checked((long)local.Budget), checked((long)local.CurrentUsage),
                    checked((long)nonLocal.Budget), checked((long)nonLocal.CurrentUsage), uma, system?.CpuAvailable ?? long.MaxValue);
            }
            catch (Exception error) when (error is SharpGenException or NotSupportedException or OverflowException)
            {
                // 予算照会がない機種では最小構成まで確保を試す。デバイス喪失なら処理を中断する。
                device.DeviceRemovedReason.CheckError();
                return system;
            }
        }
    }

    // GPU の処理完了が確認できていないネイティブ参照だけをここに保持する。
    internal static class NativeResourceIsolation
    {
        private static readonly ConcurrentBag<ComObject[]> bundles = [];
        internal static void Retain(IEnumerable<ComObject> resources)
        {
            var values = resources.Distinct(ReferenceEqualityComparer.Instance).Cast<ComObject>().ToArray();
            if (values.Length == 0 || values.Any(r => r.NativePointer == 0))
            {
                throw new InvalidOperationException("Writer isolation requires live native resources.");
            }

            bundles.Add(values);
        }
        internal static ComObject[] SnapshotForTests() => bundles.SelectMany(x => x).ToArray();
    }
}
