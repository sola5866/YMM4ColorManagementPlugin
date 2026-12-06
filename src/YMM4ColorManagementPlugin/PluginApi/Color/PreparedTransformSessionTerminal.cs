namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>ホストとパイプラインは、受理した実行セッションのネイティブ資源すべての処遇が決まるまで追跡します。
    /// フレーム単位の GPU 完了は、この終了タスクとは別に確認します。</summary>
    internal interface IPreparedTransformSessionTerminal
    {
        Task TerminalCompletion
        {
            get;
        }
        void BeginTerminal();
    }
}
