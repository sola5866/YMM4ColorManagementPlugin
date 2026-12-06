using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using Vortice.Direct3D11;
using Vortice.Direct2D1;
using Vortice.DXGI;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Memory
{
    // ネイティブの所有者を渡せない呼び出しでは既存のホスト機能を使う。
    // 容量の照合とは別に、ネイティブ資源とキューを検証する。
    internal static class DirectXResourceMemory
    {
        internal static IGpuResourceMemoryBudget? For(ID3D11Device device, DirectXFrameIdentityOwner? identity = null, IGpuResourceMemoryBudget? capacity = null, IResourceMemoryHost? host = null)
        {
            using var dxgi = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgi.GetAdapter();
            var luid = adapter.Description.Luid;
            var budget = identity?.MemoryBudget ?? capacity;
            if (budget is null)
            {
                var endpoint = host ?? ParticipantRegistry.Process.CaptureSnapshot().Host as IResourceMemoryHost;
                if (endpoint is { CpuMemory: not null })
                {
                    budget = endpoint.GetAdapterMemory(luid) ?? endpoint.AdmitAdapterMemory(DirectXAdapterMemoryObservation.FromDevice(device))
                        ?? throw new InvalidOperationException("adapter-memory-owner-unavailable:" + luid);
                }
            }
            if (budget is not null && budget.AdapterLuid != luid)
            {
                throw new InvalidOperationException("resource-budget-wrong-adapter");
            }

            return budget;
        }
        internal static IGpuResourceMemoryBudget? For(ID2D1DeviceContext context, IGpuResourceMemoryBudget? capacity = null, IResourceMemoryHost? host = null)
        {
            using var device = context.Device;
            using var d2d = device.QueryInterface<ID2D1Device2>();
            using var dxgi = d2d.DxgiDevice;
            using var d3d = dxgi.QueryInterface<ID3D11Device>();
            return For(d3d, capacity: capacity, host: host);
        }
        internal static long BitmapBytes(ID2D1DeviceContext context, int width, int height, Format format)
        {
            if (width < 1 || height < 1 || width > context.MaximumBitmapSize || height > context.MaximumBitmapSize)
            {
                throw new NotSupportedException("bitmap-device-dimensions:" + width + "x" + height + ":maximum=" + context.MaximumBitmapSize);
            }

            if (!context.IsDxgiFormatSupported(format))
            {
                throw new NotSupportedException("bitmap-device-format:" + format);
            }

            var pixelBytes = format switch
            {
                Format.R32G32B32A32_Float => 16,
                Format.R16G16B16A16_Float => 8,
                Format.B8G8R8A8_UNorm or Format.R8G8B8A8_UNorm => 4,
                _ => throw new NotSupportedException("bitmap-storage-format:" + format)
            };
            return checked((long)width * height * pixelBytes);
        }
        internal static IResourceMemoryAllocation? Reserve(IGpuResourceMemoryBudget? budget, long textureBytes, long stagingBytes, string purpose)
        {
            if (budget is null)
            {
                return null; // 単体動作や従来のプロバイダーでも、ネイティブ側の機能の制約は適用される。
            }

            return budget.SystemMemory ? budget.Reserve(checked(textureBytes + stagingBytes), 0, purpose) : budget.Reserve(textureBytes, stagingBytes, purpose);
        }
    }

    // 参照は一つの実割り当ての別名を数える。ネイティブ資源のアクセス権限と GPU 完了は別に扱う。
    // 参照を返却できる時点は、既存の所有者が判定する。
    internal sealed class SharedResourceMemoryAllocation : IDisposable
    {
        private sealed class State(IResourceMemoryAllocation allocation)
        {
            internal readonly object Gate = new(); internal readonly IResourceMemoryAllocation Allocation = allocation; internal int References = 1;
        }
        private State? state;
        private SharedResourceMemoryAllocation(IResourceMemoryAllocation allocation) => state = new(allocation);
        internal static SharedResourceMemoryAllocation? Own(IResourceMemoryAllocation? allocation)
        {
            if (allocation is null)
            {
                return null;
            }

            try
            {
                return new(allocation);
            }
            catch (Exception primary) { try { allocation.Dispose(); } catch (Exception cleanup) { throw new AggregateException(primary, cleanup); } throw; }
        }
        private SharedResourceMemoryAllocation(State state) => this.state = state;
        internal SharedResourceMemoryAllocation Share()
        {
            var current = state ?? throw new ObjectDisposedException(nameof(SharedResourceMemoryAllocation));
            lock (current.Gate)
            {
                if (current.References == 0)
                {
                    throw new ObjectDisposedException(nameof(SharedResourceMemoryAllocation));
                }

                var shared = new SharedResourceMemoryAllocation(current);
                current.References = checked(current.References + 1);
                return shared;
            }
        }
        internal void Commit()
        {
            var current = state ?? throw new ObjectDisposedException(nameof(SharedResourceMemoryAllocation));
            lock (current.Gate)
            {
                current.Allocation.Commit();
            }
        }
        internal void Isolate()
        {
            var current = state;
            if (current is null)
            {
                return;
            }

            lock (current.Gate)
            {
                current.Allocation.Isolate();
            }
        }
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref state, null);
            if (current is null)
            {
                return;
            }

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
