namespace YMM4ColorManagementPlugin.PluginApi.Preview
{
    internal enum PreviewOwnerTerminalOutcome
    {
        Unconfirmed = 0,
        Completed = 1,
        Isolated = 2,
    }

    /// <summary>一回の起動に対応する終了結果です。Completion が失敗またはキャンセルされた場合、
    /// 同じ世代の Isolated だけが、その状態より優先されます。未知の値、タスクの失敗、
    /// 従来の失敗結果と矛盾する Completed は、解放できることの証明には使えません。</summary>
    internal sealed record PreviewOwnerTerminalResult(
        long HostGeneration, long OwnerGeneration, PreviewOwnerTerminalOutcome Outcome, string Reason);

}
