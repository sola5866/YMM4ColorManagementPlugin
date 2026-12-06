using Microsoft.Win32;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    internal static class D3D11AdapterIdentityReader
    {
        /// <summary>デバイスを所有する DXGI アダプターの LUID を取得します。識別できない場合は null を返します。</summary>
        internal static AdapterResourceIdentity? TryReadResourceIdentity(ID3D11Device device)
        {
            try
            {
                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                using var adapter1 = adapter.QueryInterface<IDXGIAdapter1>();
                var luid = adapter1.Description1.Luid;
                var result = new AdapterResourceIdentity(luid);
                return result.IsKnown ? result : null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }

        internal static GpuAdapterDiagnostics? TryReadDiagnostics(ID3D11Device device)
        {
            try
            {
                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                using var adapter1 = adapter.QueryInterface<IDXGIAdapter1>();
                return ReadDiagnostics(adapter1);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }

        internal static GpuAdapterDiagnostics? TryReadDiagnostics(long luid)
        {
            if (luid == 0)
            {
                return null;
            }

            try
            {
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (int i = 0; i < factory.GetAdapterCount1(); i++)
                {
                    using var adapter = factory.GetAdapter1(i);
                    if (adapter.Description1.Luid == luid)
                    {
                        return ReadDiagnostics(adapter);
                    }
                }
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }

        private static GpuAdapterDiagnostics ReadDiagnostics(IDXGIAdapter1 adapter)
        {
            var d = adapter.Description1;
            long? driverVersion = null;
            try
            {
                adapter.CheckInterfaceSupport<ID3D11Device>(out long value);
                if (value == 0)
                {
                    value = TryReadInstalledDriverVersion(d.VendorId, d.DeviceId) ?? 0;
                }

                if (value != 0)
                {
                    driverVersion = value;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { driverVersion = null; }
            return new(d.Description.TrimEnd('\0'), d.VendorId, d.DeviceId, driverVersion);
        }

        private static long? TryReadInstalledDriverVersion(int vendorId, int deviceId)
        {
            try
            {
                const string displayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                var hardwarePrefix = $"pci\ven_{vendorId:X4}&dev_{deviceId:X4}";
                using var root = Registry.LocalMachine.OpenSubKey(displayClass);
                if (root is null)
                {
                    return null;
                }

                for (var index = 0; index < 100; index++)
                {
                    using var candidate = root.OpenSubKey(index.ToString("D4"));
                    if (candidate is null)
                    {
                        continue;
                    }

                    var matching = candidate.GetValue("MatchingDeviceId") as string;
                    if (matching is null || !matching.StartsWith(hardwarePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var text = candidate.GetValue("DriverVersion") as string;
                    if (text is null)
                    {
                        return null;
                    }

                    var parts = text.Split('.');
                    if (parts.Length != 4 || !parts.All(p => ushort.TryParse(p, out _)))
                    {
                        return null;
                    }

                    return unchecked((long)(((ulong)ushort.Parse(parts[0]) << 48) | ((ulong)ushort.Parse(parts[1]) << 32) |
                        ((ulong)ushort.Parse(parts[2]) << 16) | ushort.Parse(parts[3])));
                }
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        }
    }
}
