namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    /// <summary>取得できたアダプター情報を診断とログの照合に使います。</summary>
    internal sealed record GpuAdapterDiagnostics(
        string? Description,
        int? VendorId,
        int? DeviceId,
        long? DriverVersion);
}
