namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    internal enum GpuVendor
    {
        Unknown,
        Intel,
        Nvidia,
        Amd,
        Microsoft
    }

    /// <summary>DXGI の識別子から直接入力の対象を分類します。同一デバイスの確認は完了キューが行います。</summary>
    internal readonly record struct GpuAdapterIdentity(int VendorId, int DeviceId)
    {
        internal GpuVendor Vendor => VendorId switch
        {
            0x8086 => GpuVendor.Intel,
            0x10DE => GpuVendor.Nvidia,
            0x1002 => GpuVendor.Amd,
            0x1414 => GpuVendor.Microsoft,
            _ => GpuVendor.Unknown
        };
    }
}
