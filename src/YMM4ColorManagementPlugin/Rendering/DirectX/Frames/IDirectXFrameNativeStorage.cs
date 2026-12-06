namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>出力元が所有するストレージです。隔離では上流の借用を返す前にネイティブ参照だけを移します。
    /// CPU 側の権限、フレームの登録、コールバック、タスクは隔離先に渡しません。</summary>
    internal interface IDirectXFrameNativeStorage : IDisposable
    {
        void Isolate();
    }

    // 必要に応じて画素ストレージの容量を計上する。外側のネイティブ参照の返却に失敗した場合は、
    // 下流の片付けが最後の予約トークンを返す前に呼び出す。
    internal interface IDirectXFrameMemoryAccounting
    {
        void NativeReturnFailed();
    }
}
