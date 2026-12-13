namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    /// <summary>
    /// 公開スロットの退役を判断するための完了・返却状態を保持する。
    /// </summary>
    internal sealed record D3D11PublicationRetirementSnapshot(
        D3D11PublicationSlotState State,
        bool ProducerCompleted,
        bool LocalGraphDisconnected,
        bool HostLeaseReturned,
        long ResourceGeneration,
        long FrameSequence);
}
