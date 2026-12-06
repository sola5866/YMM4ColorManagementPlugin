using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>ネイティブキャプチャの内部境界です。Poll は待機せず、所有者のスレッドからだけ呼べます。
    /// Abandon は受付を終了します。GPU 完了を証明したり、資源の返却を許可したりしません。</summary>
    internal interface ICompositeFrameCapture
    {
        CompositeFrameStatus Poll(bool readPixels, out byte[]? rgba16f);
        void Abandon(CompositeFrameStatus reason);
    }

    /// <summary>結果に関わらず、ネイティブ資源の容量予約を引き取ります。成功したキャプチャは、
    /// 実際に完了するまで、または完了不明の処理として期限を定めずに予約を保持します。</summary>
    internal delegate CompositeFrameStatus CompositeFrameCaptureFactory(HostObjectId source, CompositeFrameInfo info,
        ExecutionContextStamp context, IDisposable ownedNativeReservation, out ICompositeFrameCapture? capture);
}
