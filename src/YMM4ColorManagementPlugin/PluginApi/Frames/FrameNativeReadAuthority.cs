using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>パイプラインが発行する同期評価の借用です。資源の所有権、ネイティブ資源の有効性、
    /// GPU 完了はこの借用で得られません。用途ごとの発行元が既存の正確な CPU スコープを照合します。</summary>
    internal interface IFrameNativeReadAuthority
    {
        FrameStamp Frame
        {
            get;
        }
        ExecutionContextStamp Context
        {
            get;
        }
        bool IsCurrent
        {
            get;
        }
    }

    /// <summary>同一のカラーマネジメントトランザクションを対象に、ルートの Update、トークン、スレッド、処理中の受付状態を確認します。
    /// そのトランザクションが終了または閉鎖すると借用も無効になります。Retain で再発行はできません。</summary>
    internal interface IFrameUpdateReadAuthority : IFrameNativeReadAuthority
    {
    }
}
