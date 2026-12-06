using System.Reflection;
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
        private readonly object? endpoint;
        private readonly Dictionary<long, InputGpuMemoryBudget> adapters = [];
        private static readonly Lazy<InputCpuMemoryBudget> standaloneCpu = new(InputCpuMemoryBudget.Standalone);
        private static readonly Dictionary<long, InputGpuMemoryBudget> standaloneAdapters = [];
        internal InputCpuMemoryBudget CpuMemory
        {
            get;
        }
        internal InputMemoryHost(object? endpoint = null)
        {
            this.endpoint = endpoint;
            CpuMemory = endpoint is null ? standaloneCpu.Value : new(InputMemoryBinding.Call<Func<object>>(endpoint, "GetCpuBudget")());
        }
        internal InputGpuMemoryBudget? GetAdapterMemory(long luid)
        {
            var budgets = endpoint is null ? standaloneAdapters : adapters;
            lock (budgets)
            {
                return budgets.GetValueOrDefault(luid);
            }
        }
        internal InputGpuMemoryBudget AdmitAdapterMemory(InputAdapterMemoryObservation observation)
        {
            var budgets = endpoint is null ? standaloneAdapters : adapters;
            using (observation)
            {
                lock (budgets)
                {
                    if (budgets.TryGetValue(observation.AdapterLuid, out var existing))
                    {
                        return existing;
                    }

                    InputGpuMemoryBudget budget;
                    if (endpoint is null)
                    {
                        budget = InputGpuMemoryBudget.Standalone(CpuMemory, observation.AdapterLuid, observation.SystemMemory);
                    }
                    else
                    {
                        var owner = InputMemoryBinding.Call<Func<long, object, object>>(endpoint, "GetAdapterBudget")(observation.AdapterLuid, observation.Device);
                        budget = new(owner, CpuMemory, observation.AdapterLuid);
                    }
                    budgets.Add(observation.AdapterLuid, budget);
                    return budget;
                }
            }
        }
    }
    internal static class InputMemoryBinding
    {
        internal static T Call<T>(object owner, string name) where T : Delegate
        {
            var invoke = typeof(T).GetMethod("Invoke")!;
            var method = owner.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public,
                invoke.GetParameters().Select(p => p.ParameterType).ToArray());
            if (method?.ReturnType != invoke.ReturnType)
            {
                throw new NotSupportedException("input-memory-contract:" + name);
            }

            return method.CreateDelegate<T>(owner);
        }
        internal static Func<long> OptionalReader(object owner)
        {
            try
            {
                return Call<Func<long>>(owner, "GetOptionalCacheBytes");
            }
            catch (NotSupportedException) { return static () => 0; }
        }
        internal static long OptionalBytes(Func<long> read)
        {
            try
            {
                return Math.Max(0, read());
            }
            catch (Exception) { return 0; }
        }
        internal static bool? Classification(object owner)
        {
            try
            {
                if (!Call<Func<bool>>(owner, "GetSystemMemoryKnown")())
                {
                    return null;
                }

                return Call<Func<bool>>(owner, "GetSystemMemory")();
            }
            catch (Exception) { return null; }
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
                return InputMemoryBinding.OptionalBytes(optional);
            }
        }
        internal InputCpuMemoryBudget(object endpoint)
        {
            reserve = InputMemoryBinding.Call<Func<long, string, bool, (Action, Action, Action, Action<long>?)>>(endpoint, "Reserve");
            allocate = InputMemoryBinding.Call<Func<int, string, byte[]>>(endpoint, "AllocateBytes");
            adopt = InputMemoryBinding.Call<Action<byte[], string>>(endpoint, "AdoptBytes");
            optional = InputMemoryBinding.OptionalReader(endpoint);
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
        private readonly Func<long>? optional;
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
        internal InputGpuMemoryBudget(object endpoint, InputCpuMemoryBudget cpu, long luid)
        {
            Cpu = cpu;
            AdapterLuid = luid;
            reserve = InputMemoryBinding.Call<Func<long, long, string, bool, (Action, Action, Action)>>(endpoint, "Reserve");
            var classification = InputMemoryBinding.Classification(endpoint);
            SystemMemory = classification ?? false;
            SystemMemoryKnown = classification.HasValue;
            optional = InputMemoryBinding.OptionalReader(endpoint);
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

            if (optional is not null)
            {
                return InputMemoryBinding.OptionalBytes(optional);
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
    // FFmpeg のネイティブ資源確保やドライバーの失敗にも、この終了区分を使う。
    internal sealed class InputMemoryLimitException(string reason, Exception? inner = null) : NotSupportedException("resource-limit:" + reason, inner);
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

    internal sealed class InputMemoryShare : IDisposable
    {
        private sealed class State(InputMemoryAllocation allocation)
        {
            internal readonly object Gate = new(); internal readonly InputMemoryAllocation Allocation = allocation; internal int References = 1;
        }
        private State? state;
        private InputMemoryShare(State current) => state = current;
        internal static InputMemoryShare? Own(InputMemoryAllocation? allocation)
        {
            if (allocation is null)
            {
                return null;
            }

            try
            {
                return new(new(allocation));
            }
            catch { allocation.Dispose(); throw; }
        }
        internal InputMemoryShare Share()
        {
            var current = state ?? throw new ObjectDisposedException(nameof(InputMemoryShare));
            lock (current.Gate)
            {
                if (current.References == 0)
                {
                    throw new ObjectDisposedException(nameof(InputMemoryShare));
                }

                var share = new InputMemoryShare(current);
                current.References = checked(current.References + 1);
                return share;
            }
        }
        internal void Commit()
        {
            var current = state ?? throw new ObjectDisposedException(nameof(InputMemoryShare));
            lock (current.Gate)
            {
                current.Allocation.Commit();
            }
        }
        internal void Isolate()
        {
            var current = state;
            if (current is not null)
            {
                lock (current.Gate)
                {
                    current.Allocation.Isolate();
                }
            }
        }
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref state, null);
            if (current is not null)
            {
                lock (current.Gate)
                {
                    if (--current.References == 0)
                    {
                        current.Allocation.Dispose();
                    }
                }
            }
        }
    }
}
