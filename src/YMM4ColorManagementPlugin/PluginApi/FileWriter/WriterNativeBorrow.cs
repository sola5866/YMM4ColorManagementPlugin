using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.FileWriter
{
    /// <summary>所有権付きの CPU 読取り参照を内部で同期転送します。この転送ではネイティブ資源の有効性と
    /// GPU 完了を保証しません。Rendering は発行した終了通知のペイロードが同一であることを確認します。</summary>
    internal interface IFrameLeaseBorrowForwarder
    {
        void Borrow(Action<IColorFrame> callback);
    }

}
