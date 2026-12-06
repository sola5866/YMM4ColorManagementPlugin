using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory
{
    // BCL 型だけを使い、該当するホストが保有する割り当て台帳へ接続する。
    // コールバックは容量の確保だけを仲介し、入力の所有者が後片付けしている間も利用できる。
    internal sealed class InputMemoryEndpoint
    {
        private readonly IResourceMemoryHost host;
        internal InputMemoryEndpoint(IResourceMemoryHost host, ID2D1DeviceContext? context = null)
        {
            this.host = host;
            if (context is not null)
            {
                _ = DirectXResourceMemory.For(context, host: host) ?? throw new InvalidOperationException("Input adapter budget is unavailable.");
            }
        }
        internal static object ForCpu(ICpuResourceMemoryBudget budget) => new Cpu(budget);
        public object GetCpuBudget() => new Cpu(host.CpuMemory ?? throw new InvalidOperationException("Input CPU budget is unavailable."));
        public object GetAdapterBudget(long luid, object nativeDevice)
        {
            var device = nativeDevice as Vortice.Direct3D11.ID3D11Device ?? throw new ArgumentException("Input adapter requires its native device.", nameof(nativeDevice));
            var budget = DirectXResourceMemory.For(device, host: host) ?? throw new InvalidOperationException("Input adapter was not admitted.");
            if (budget.AdapterLuid != luid)
            {
                throw new InvalidOperationException("Input adapter observation differs.");
            }

            return new Gpu(budget);
        }
        private sealed class Cpu(ICpuResourceMemoryBudget budget)
        {
            public long GetOptionalCacheBytes() => budget.OptionalCacheBytes;
            public (Action, Action, Action, Action<long>?) Reserve(long bytes, string purpose, bool alreadyAllocated)
            {
                var allocation = budget.Reserve(bytes, purpose, alreadyAllocated);
                return (allocation.Commit, allocation.Isolate, allocation.Dispose, allocation.ReduceTo);
            }
            public byte[] AllocateBytes(int length, string purpose) => budget.AllocateBytes(length, purpose);
            public void AdoptBytes(byte[] bytes, string purpose) => budget.AdoptBytes(bytes, purpose);
        }
        private sealed class Gpu(IGpuResourceMemoryBudget budget)
        {
            public bool GetSystemMemory() => budget.SystemMemory;
            public bool GetSystemMemoryKnown() => budget.SystemMemoryKnown;
            public long GetOptionalCacheBytes() => budget.OptionalCacheBytes;
            public (Action, Action, Action) Reserve(long local, long nonLocal, string purpose, bool alreadyAllocated)
            {
                var allocation = budget.Reserve(local, nonLocal, purpose, alreadyAllocated);
                return (allocation.Commit, allocation.Isolate, allocation.Dispose);
            }
        }
    }
}
