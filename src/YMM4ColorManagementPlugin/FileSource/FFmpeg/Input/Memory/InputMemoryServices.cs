using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;

#if YMM4_CST_STANDALONE
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Execution.Memory
#elif YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Execution.Memory
#else
namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory
#endif
{

    // 入力ソース内のメモリ使用量を管理する。ネイティブ資源とフレームの操作権限は入力ソースの所有者が持つ。
    internal sealed class InputMemoryHost
    {
        private static readonly Lazy<InputCpuMemoryBudget> cpu = new(InputCpuMemoryBudget.Standalone);
        private static readonly Dictionary<long, InputGpuMemoryBudget> budgets = [];
        internal InputCpuMemoryBudget CpuMemory => cpu.Value;
        internal InputGpuMemoryBudget? GetAdapterMemory(long luid)
        {
            lock (budgets)
            {
                return budgets.GetValueOrDefault(luid);
            }
        }
        internal InputGpuMemoryBudget AdmitAdapterMemory(InputAdapterMemoryObservation observation)
        {
            using (observation)
            {
                lock (budgets)
                {
                    if (budgets.TryGetValue(observation.AdapterLuid, out var existing))
                    {
                        return existing;
                    }

                    var budget = InputGpuMemoryBudget.Standalone(CpuMemory, observation.AdapterLuid, observation.SystemMemory);
                    budgets.Add(observation.AdapterLuid, budget);
                    return budget;
                }
            }
        }
    }
    internal sealed class InputMemoryAllocation : IDisposable
    {
        private readonly Action commit, isolate, dispose;
        private readonly Action<long>? reduce;
        private int returned;
        internal InputMemoryAllocation((Action Commit, Action Isolate, Action Dispose, Action<long>? Reduce) operations)
        {
            commit = operations.Commit;
            isolate = operations.Isolate;
            dispose = operations.Dispose;
            reduce = operations.Reduce;
        }
        internal void Commit() => commit();
        internal void Isolate() => isolate();
        internal void ReduceTo(long bytes) => (reduce ?? throw new InvalidOperationException("GPU allocation cannot be reduced."))(bytes);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref returned, 1) == 0)
            {
                dispose();
            }
        }
    }
    internal sealed class InputCpuMemoryBudget
    {
        private readonly Func<long, string, bool, (Action, Action, Action, Action<long>?)> reserve;
        private readonly Func<int, string, byte[]> allocate;
        private readonly Action<byte[], string> adopt;
        private readonly Func<long> optional;
        internal static Func<long>? OptionalStandaloneForTests;
        internal static long OptionalReadsForTests;
        internal long OptionalCacheBytes
        {
            get
            {
                Interlocked.Increment(ref OptionalReadsForTests);
                try { return Math.Max(0, optional()); }
                catch (Exception) { return 0; }
            }
        }
        internal InputCpuMemoryBudget(Func<long, string, bool, (Action, Action, Action, Action<long>?)> reserve,
            Func<int, string, byte[]> allocate, Action<byte[], string> adopt, Func<long> optional)
        {
            this.reserve = reserve;
            this.allocate = allocate;
            this.adopt = adopt;
            this.optional = optional;
        }
        private InputCpuMemoryBudget(LocalAccounting accounting)
        {
            reserve = (bytes, _, _) => accounting.Reserve(bytes);
            allocate = (length, purpose) => { var claim = Reserve(length, purpose); try { var data = new byte[length]; claim.Commit(); arrays.Add(data, new(claim)); return data; } catch { claim.Dispose(); throw; } };
            adopt = (data, purpose) => { lock (arrays) { if (arrays.TryGetValue(data, out _)) { return; } var claim = Reserve(data.LongLength, purpose, true); try { claim.Commit(); arrays.Add(data, new(claim)); } catch { claim.Dispose(); throw; } } };
            optional = () => { if (OptionalStandaloneForTests is { } read) { return read(); } var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes; var used = GC.GetTotalMemory(false); return available <= 0 || used < 0 || used >= available ? 0 : Math.Min((available - used) / 8, 256L * 1024 * 1024); };
        }
        private static readonly ConditionalWeakTable<byte[], ArrayClaim> arrays = new();
        private sealed class ArrayClaim(InputMemoryAllocation allocation)
        {
            ~ArrayClaim()
            {
                allocation.Dispose();
            }
        }
        internal static InputCpuMemoryBudget Standalone() => new(new LocalAccounting());
        internal InputMemoryAllocation Reserve(long bytes, string purpose, bool alreadyAllocated = false)
        {
            if (bytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(bytes));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
            return new(reserve(bytes, purpose, alreadyAllocated));
        }
        internal byte[] AllocateBytes(int length, string purpose) => allocate(length, purpose);
        internal void AdoptBytes(byte[] bytes, string purpose) => adopt(bytes, purpose);
        internal sealed class LocalAccounting
        {
            private readonly object gate = new(); private long used;
            internal long Used
            {
                get
                {
                    lock (gate)
                    {
                        return used;
                    }
                }
            }
            internal (Action, Action, Action, Action<long>?) Reserve(long bytes)
            {
                if (bytes < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(bytes));
                }

                lock (gate)
                {
                    used = checked(used + bytes);
                }

                var size = bytes;
                bool isolated = false, returned = false;
                return (() => { }, () => { lock (gate) { isolated = true; } }, () => { lock (gate) { if (returned || isolated) { return; } returned = true; used -= size; } },
                    next => { lock (gate) { if (returned || isolated || next < 0 || next > size) { throw new InvalidOperationException("source-accounting-reduction"); } used -= size - next; size = next; } }
                );
            }
        }
    }
    internal sealed class InputGpuMemoryBudget
    {
        private readonly Func<long, long, string, bool, (Action, Action, Action)> reserve;
        internal InputCpuMemoryBudget Cpu
        {
            get;
        }
        internal long AdapterLuid
        {
            get;
        }
        internal bool SystemMemory
        {
            get;
        }
        internal bool SystemMemoryKnown
        {
            get;
        }
        private InputGpuMemoryBudget(InputCpuMemoryBudget cpu, long luid, bool? systemMemory)
        {
            Cpu = cpu;
            AdapterLuid = luid;
            SystemMemory = systemMemory ?? false;
            SystemMemoryKnown = systemMemory.HasValue;
            var local = new InputCpuMemoryBudget.LocalAccounting();
            var staging = new InputCpuMemoryBudget.LocalAccounting();
            reserve = (bytes, other, _, _) =>
            {
                var first = new InputMemoryAllocation(local.Reserve(bytes));
                InputMemoryAllocation? second = null;
                try
                {
                    second = new(staging.Reserve(other));
                    var owned = second;
                    return (() => { first.Commit(); owned.Commit(); }, () => { first.Isolate(); owned.Isolate(); }, () => { try { first.Dispose(); } finally { owned.Dispose(); } }
                    );
                }
                catch { first.Dispose(); second?.Dispose(); throw; }
            };
        }
        // プロセス全体で共有する単体動作用の計上表に、ネイティブ資源の所有者を保持しない。
        // 動作中の入力ソースが任意の先読みを要求するときだけ、デバイスを借用する。
        internal long GetOptionalCacheBytes(ID3D11Device device)
        {
            device.DeviceRemovedReason.CheckError();
            using var observation = InputAdapterMemoryObservation.FromDevice(device);
            if (observation.AdapterLuid != AdapterLuid)
            {
                throw new InvalidOperationException("resource-budget-wrong-adapter");
            }

            try
            {
                var value = observation.Read();
                if (value.Item1 <= 0 || value.Item2 < 0 || value.Item3 < 0 || value.Item4 < 0)
                {
                    return 0;
                }

                return Math.Min(Math.Max(0, value.Item1 - value.Item2) / 8, 256L * 1024 * 1024);
            }
            catch (Exception) { return 0; }
        }
        internal static InputGpuMemoryBudget Standalone(InputCpuMemoryBudget cpu, long luid, bool? systemMemory) => new(cpu, luid, systemMemory);
        internal InputMemoryAllocation Reserve(long local, long nonLocal, string purpose, bool alreadyAllocated = false)
        {
            if (local < 0 || nonLocal < 0)
            {
                throw new ArgumentOutOfRangeException();
            }

            _ = checked(local + nonLocal);
            ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
            var lease = reserve(local, nonLocal, purpose, alreadyAllocated);
            return new((lease.Item1, lease.Item2, lease.Item3, null));
        }
    }
    internal sealed class InputAdapterMemoryObservation : IDisposable
    {
        private readonly IDXGIAdapter adapter;
        internal ID3D11Device Device
        {
            get;
        }
        internal bool? SystemMemory
        {
            get;
        }
        internal long AdapterLuid
        {
            get;
        }
        internal static Func<IDXGIAdapter, IDXGIAdapter3?>? OpenOptionalForTests;
        internal static Func<IDXGIAdapter3, (long, long, long, long, bool)>? ReadOptionalForTests;
        internal static long AcquiredForTests, ReturnedForTests, OptionalAcquiredForTests, OptionalReturnedForTests;
        private bool closed;
        private InputAdapterMemoryObservation(ID3D11Device device)
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            adapter = dxgi.GetAdapter();
            try
            {
                Device = device.QueryInterface<ID3D11Device>();
            }
            catch { adapter.Dispose(); throw; }
            try
            {
                AdapterLuid = adapter.Description.Luid;
                try
                {
                    var options = new FeatureDataD3D11Options2();
                    if (device.CheckFeatureSupport(Vortice.Direct3D11.Feature.D3D11Options2, ref options))
                    {
                        SystemMemory = options.UnifiedMemoryArchitecture;
                    }
                }
                catch (Exception) { }
                Interlocked.Increment(ref AcquiredForTests);
            }
            catch { Device.Dispose(); adapter.Dispose(); throw; }
        }
        internal static InputAdapterMemoryObservation FromDevice(ID3D11Device device) => new(device);
        internal (long, long, long, long, bool) Read()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var modern = OpenOptionalForTests is { } open ? open(adapter) : adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
            if (modern is null)
            {
                throw new NotSupportedException("optional-gpu-memory-observation-unavailable");
            }

            Interlocked.Increment(ref OptionalAcquiredForTests);
            try
            {
                if (ReadOptionalForTests is { } read)
                {
                    return read(modern);
                }

                var a = modern.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                var b = modern.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                return (checked((long)a.Budget), checked((long)a.CurrentUsage), checked((long)b.Budget), checked((long)b.CurrentUsage), SystemMemory ?? false);
            }
            finally { try { modern.Dispose(); } finally { Interlocked.Increment(ref OptionalReturnedForTests); } }
        }
        public void Dispose()
        {
            if (closed)
            {
                return;
            }

            closed = true;
            try
            {
                adapter.Dispose();
            }
            finally { try { Device.Dispose(); } finally { Interlocked.Increment(ref ReturnedForTests); } }
        }
    }
    internal static class InputResourceMemory
    {
        internal static InputGpuMemoryBudget? For(ID3D11Device device, InputGpuMemoryBudget? capacity = null, InputMemoryHost? host = null)
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            var luid = adapter.Description.Luid;
            var budget = capacity ?? host?.GetAdapterMemory(luid) ?? host?.AdmitAdapterMemory(InputAdapterMemoryObservation.FromDevice(device));
            if (budget is not null && budget.AdapterLuid != luid)
            {
                throw new InvalidOperationException("resource-budget-wrong-adapter");
            }

            return budget;
        }
        internal static InputGpuMemoryBudget? For(ID2D1DeviceContext context, InputGpuMemoryBudget? capacity = null, InputMemoryHost? host = null)
        {
            using var device = context.Device;
            using var d2d = device.QueryInterface<ID2D1Device2>();
            using var dxgi = d2d.DxgiDevice;
            using var d3d = dxgi.QueryInterface<ID3D11Device>();
            return For(d3d, capacity, host);
        }
        internal static InputMemoryAllocation? Reserve(InputGpuMemoryBudget? budget, long texture, long staging, string purpose) => budget is null ? null : budget.SystemMemory ? budget.Reserve(checked(texture + staging), 0, purpose) : budget.Reserve(texture, staging, purpose);
    }
}
