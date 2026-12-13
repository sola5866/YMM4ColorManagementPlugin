namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    /// <summary>
    /// GPU 書き込みと消費側への引き渡しに応じた公開スロットの状態を表す。
    /// </summary>
    internal enum D3D11PublicationSlotState
    {
        Available,
        ProducerWriting,
        ProducerComplete,
        ConsumerOrdered,
        Quarantined,
    }
}
