namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff.D3D11
{
    /// <summary>D3D11 資源を所有するアダプターを識別します。対応機能の判定は別に行います。</summary>
    internal readonly record struct AdapterResourceIdentity(long Luid)
    {
        internal bool IsKnown => Luid != 0;
    }
}
