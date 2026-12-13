using YMM4ColorManagementPlugin.PluginApi.Color;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory
{
    // 基底のアダプター識別情報を所有する。オプションの容量照会インターフェイスは Read の間だけ取得する。
    internal sealed class DirectXAdapterMemoryObservation : IResourceMemoryObservation
    {
        private readonly object gate = new();
        private readonly IDXGIAdapter adapter;
        private readonly bool? systemMemory;
        private bool closed;
        internal static Func<IDXGIAdapter, IDXGIAdapter3?>? OpenOptionalForTests;
        internal static Func<IDXGIAdapter3, GpuMemoryAvailability>? ReadOptionalForTests;
        internal static long AcquiredForTests, ReturnedForTests, OptionalAcquiredForTests, OptionalReturnedForTests;
        internal long AdapterLuid
        {
            get;
        }
        long IResourceMemoryObservation.AdapterLuid => AdapterLuid;
        bool? IResourceMemoryObservation.SystemMemory => systemMemory;
        internal bool SystemMemoryKnown => systemMemory.HasValue;
        GpuMemoryAvailability IResourceMemoryObservation.Read() => Read();
        internal DirectXAdapterMemoryObservation(ID2D1DeviceContext context)
        {
            using var device = context.Device;
            using var modern = device.QueryInterface<ID2D1Device2>();
            using var dxgi = modern.DxgiDevice;
            using var d3d = dxgi.QueryInterface<ID3D11Device>();
            (adapter, AdapterLuid, systemMemory) = Acquire(d3d);
        }
        private DirectXAdapterMemoryObservation(ID3D11Device device)
        {
            (adapter, AdapterLuid, systemMemory) = Acquire(device);
        }
        private static (IDXGIAdapter, long, bool?) Acquire(ID3D11Device device)
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            var actual = dxgi.GetAdapter();
            try
            {
                var luid = actual.Description.Luid;
                bool? system = null;
                try
                {
                    var options = new FeatureDataD3D11Options2();
                    if (device.CheckFeatureSupport(Vortice.Direct3D11.Feature.D3D11Options2, ref options))
                    {
                        system = options.UnifiedMemoryArchitecture;
                    }
                }
                catch (Exception) { /* オプションの分類情報は不明のまま。 */ }
                Interlocked.Increment(ref AcquiredForTests);
                return (actual, luid, system);
            }
            catch { actual.Dispose(); throw; }
        }
        internal static DirectXAdapterMemoryObservation FromContext(ID2D1DeviceContext context) => new(context);
        internal static DirectXAdapterMemoryObservation FromDevice(ID3D11Device device) => new(device);
        internal GpuMemoryAvailability Read()
        {
            lock (gate)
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

                    var local = modern.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                    var nonLocal = modern.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                    return new(checked((long)local.Budget), checked((long)local.CurrentUsage), checked((long)nonLocal.Budget),
                        checked((long)nonLocal.CurrentUsage), systemMemory ?? false, systemMemory.HasValue);
                }
                finally { try { modern.Dispose(); } finally { Interlocked.Increment(ref OptionalReturnedForTests); } }
            }
        }
        public void Dispose()
        {
            lock (gate)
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
                finally { Interlocked.Increment(ref ReturnedForTests); }
            }
        }
    }
}
