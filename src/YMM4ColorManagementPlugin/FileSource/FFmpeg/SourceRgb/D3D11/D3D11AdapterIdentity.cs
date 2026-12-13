using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11
{
    internal static class D3D11AdapterIdentity
    {
        /// <summary>借用したデバイスが属する DXGI アダプターの LUID を取得する。</summary>
        internal static long GetAdapterLuid(ID3D11Device device)
        {
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            dxgiDevice.GetAdapter(out var adapter).CheckError();
            using (adapter)
            {
                return adapter.Description.Luid;
            }
        }
    }
}
