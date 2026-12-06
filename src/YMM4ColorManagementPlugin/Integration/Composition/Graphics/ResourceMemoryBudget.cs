using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Runtime.InteropServices;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Integration.Composition.Graphics
{
    // 受付スコープは中核が所有する。割当済みのメモリーは世代をまたいでプロセスとアダプターの使用量に計上する。
    // 台帳では容量と状態を扱い、ネイティブ資源自体の識別子は保持しない。
    internal static class ResourceMemoryBudget
    {
        internal sealed class State
        {
            internal readonly object Gate = new();
            internal long Allocated, Pending, Isolated, Peak;
            internal (long Allocated, long Pending, long Isolated, long Peak) Snapshot()
            {
                lock (Gate)
                {
                    return (Allocated, Pending, Isolated, Peak);
                }
            }
        }
        private sealed class Allocation(State state, long bytes) : ICpuResourceMemoryAllocation
        {
            private int phase; // 0 は未割り当ての予約、1 は実メモリー、2 は隔離中、3 は返却済み。
            public void ReduceTo(long remaining)
            {
                lock (state.Gate)
                {
                    if (remaining < 0 || remaining > bytes)
                    {
                        throw new ArgumentOutOfRangeException(nameof(remaining));
                    }

                    if (phase is 2 or 3)
                    {
                        throw new InvalidOperationException("memory-reservation-not-reducible");
                    }

                    if (phase == 0)
                    {
                        state.Pending -= bytes - remaining;
                    }
                    else
                    {
                        state.Allocated -= bytes - remaining;
                    }

                    bytes = remaining;
                }
            }
            public void Commit()
            {
                lock (state.Gate)
                {
                    if (phase != 0)
                    {
                        throw new InvalidOperationException("memory-reservation-already-consumed");
                    }

                    state.Pending -= bytes;
                    state.Allocated = checked(state.Allocated + bytes);
                    phase = 1;
                }
            }
            public void Isolate()
            {
                lock (state.Gate)
                {
                    if (phase is 2 or 3)
                    {
                        return;
                    }

                    if (phase == 0)
                    {
                        state.Pending -= bytes;
                        state.Allocated = checked(state.Allocated + bytes);
                    }
                    state.Isolated = checked(state.Isolated + bytes);
                    phase = 2;
                }
            }
            public void Dispose()
            {
                lock (state.Gate)
                {
                    if (phase is 2 or 3)
                    {
                        return;
                    }

                    if (phase == 0)
                    {
                        state.Pending -= bytes;
                    }
                    else
                    {
                        state.Allocated -= bytes;
                    }

                    phase = 3;
                }
            }
        }
        internal sealed class Cpu(State state, Func<CpuMemoryAvailability>? observation = null) : ICpuResourceMemoryBudget, IDisposable
        {
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], ManagedArrayClaim> arrays = new();
            private static readonly object arraysGate = new();
            internal static Exception? ManagedArrayReturnFailureForTests;
            private sealed class ManagedArrayClaim(ICpuResourceMemoryAllocation allocation)
            {
                ~ManagedArrayClaim()
                {
                    try
                    {
                        allocation.Dispose();
                    }
                    catch (Exception error) { Interlocked.CompareExchange(ref ManagedArrayReturnFailureForTests, error, null); }
                }
            }
            public byte[] AllocateBytes(int length, string purpose)
            {
                var claim = Reserve(length, purpose);
                try
                {
                    var storage = new byte[length];
                    claim.Commit();
                    lock (arraysGate)
                    {
                        arrays.Add(storage, new ManagedArrayClaim(claim));
                    }

                    return storage;
                }
                catch { claim.Dispose(); throw; }
            }
            public void AdoptBytes(byte[] storage, string purpose)
            {
                lock (arraysGate)
                {
                    if (arrays.TryGetValue(storage, out _))
                    {
                        return;
                    }

                    var claim = Reserve(storage.LongLength, purpose, alreadyAllocated: true);
                    try
                    {
                        claim.Commit();
                        arrays.Add(storage, new ManagedArrayClaim(claim));
                    }
                    catch { claim.Dispose(); throw; }
                }
            }
            private readonly Func<CpuMemoryAvailability> observe = observation ?? ReadCpu;
            private volatile bool closed;
            public long OptionalCacheBytes
            {
                get
                {
                    if (closed)
                    {
                        return 0;
                    }

                    try
                    {
                        var info = observe();
                        return closed || info.TotalPhysical <= 0 || info.TotalCommit <= 0 || info.AvailablePhysical < 0 || info.AvailableCommit < 0 ? 0 :
                            Math.Max(0, Math.Min(info.TotalPhysical / 8, Math.Min(info.AvailablePhysical / 4, info.AvailableCommit / 4)));
                    }
                    catch (Exception) { return 0; }
                }
            }
            public ICpuResourceMemoryAllocation Reserve(long bytes, string purpose, bool alreadyAllocated = false)
            {
                if (bytes < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(bytes));
                }

                ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
                lock (state.Gate)
                {
                    ObjectDisposedException.ThrowIf(closed, this);
                    var total = checked(state.Allocated + state.Pending + bytes);
                    var allocation = new Allocation(state, bytes);
                    state.Pending = checked(state.Pending + bytes);
                    state.Peak = Math.Max(state.Peak, total);
                    return allocation;
                }
            }
            public void Dispose()
            {
                lock (state.Gate)
                {
                    closed = true;
                }
            }
        }
        internal sealed class Gpu(State state, long luid, ICpuResourceMemoryBudget cpu, Func<GpuMemoryAvailability> observe,
            Action? closeObservation = null, bool? systemMemory = null) : IGpuResourceMemoryBudget, IDisposable
        {
            private readonly object observationGate = new();
            private volatile bool closed;
            public ICpuResourceMemoryBudget Cpu => cpu;
            public long AdapterLuid => luid;
            // 分類が不明なときの false は、台帳上で使う近似値に限る。
            public bool SystemMemory { get; } = systemMemory ?? false;
            public bool SystemMemoryKnown => systemMemory.HasValue;
            public long OptionalCacheBytes
            {
                get
                {
                    lock (observationGate)
                    {
                        if (closed)
                        {
                            return 0;
                        }

                        try
                        {
                            var info = observe();
                            return closed || info.LocalBudget <= 0 || info.NonLocalBudget < 0 || info.LocalUsage < 0 || info.NonLocalUsage < 0 ? 0 : info.LocalBudget / 4;
                        }
                        catch (Exception) { return 0; }
                    }
                }
            }
            public IResourceMemoryAllocation Reserve(long localBytes, long nonLocalBytes, string purpose, bool alreadyAllocated = false)
            {
                if (localBytes < 0 || nonLocalBytes < 0)
                {
                    throw new ArgumentOutOfRangeException();
                }

                ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
                var bytes = checked(localBytes + nonLocalBytes);
                IResourceMemoryAllocation? gpuClaim = null, cpuClaim = null;
                var issued = false;
                try
                {
                    lock (state.Gate)
                    {
                        ObjectDisposedException.ThrowIf(closed, this);
                        var total = checked(state.Allocated + state.Pending + bytes);
                        gpuClaim = new Allocation(state, bytes);
                        state.Pending = checked(state.Pending + bytes);
                        state.Peak = Math.Max(state.Peak, total);
                    }
                    var cpuBytes = SystemMemory ? bytes : nonLocalBytes;
                    cpuClaim = cpuBytes == 0 ? null : cpu.Reserve(cpuBytes, "gpu-system-memory:" + purpose, alreadyAllocated);
                    lock (state.Gate)
                    {
                        ObjectDisposedException.ThrowIf(closed, this);
                    }

                    var result = cpuClaim is null ? gpuClaim : new CombinedAllocation(gpuClaim, cpuClaim);
                    issued = true;
                    return result;
                }
                finally { if (!issued) { try { cpuClaim?.Dispose(); } finally { gpuClaim?.Dispose(); } } }
            }
            private sealed class CombinedAllocation(IResourceMemoryAllocation gpu, IResourceMemoryAllocation cpu) : IResourceMemoryAllocation
            {
                private readonly object gate = new();
                public void Commit()
                {
                    lock (gate)
                    {
                        gpu.Commit();
                        cpu.Commit();
                    }
                }
                public void Isolate()
                {
                    lock (gate)
                    {
                        gpu.Isolate();
                        cpu.Isolate();
                    }
                }
                public void Dispose()
                {
                    lock (gate)
                    {
                        Exception? failure = null;
                        try
                        {
                            gpu.Dispose();
                        }
                        catch (Exception error) { failure = error; }
                        try
                        {
                            cpu.Dispose();
                        }
                        catch (Exception error) { if (failure is not null) { throw new AggregateException(failure, error); } throw; }
                        if (failure is not null)
                        {
                            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                        }
                    }
                }
            }
            public void Dispose()
            {
                lock (state.Gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    closed = true;
                }
                lock (observationGate)
                {
                    closeObservation?.Invoke();
                }
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            internal uint Length, Load;
            internal ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
        internal static CpuMemoryAvailability ReadCpu()
        {
            var value = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref value))
            {
                throw new NotSupportedException("cpu-observation-unavailable");
            }

            return new(checked((long)value.TotalPhysical), checked((long)value.AvailablePhysical), checked((long)value.TotalCommit), checked((long)value.AvailableCommit));
        }
    }
}
