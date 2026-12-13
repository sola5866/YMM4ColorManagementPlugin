using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>借用した描画グラフを、描画セッションのスレッドで同期評価します。</summary>
    public delegate ColorStatus ColorOutputAction(scoped ColorGraphView frame);

    /// <summary>標準ソースの完了済み更新を描画セッションに接続します。</summary>
    /// <remarks>生の Output の画素は、成功した Update の後から次の変更開始まで有効です。
    /// UseOutput での評価はコールバック区間内で保護されます。</remarks>
    public interface IColorSourceOutput : IDisposable
    {
        /// <summary>同じ描画環境で現在の出力を借ります。expected を指定するとその更新だけを借ります。</summary>
        /// <remarks>描画の提出までをコールバック内で閉じます。借りた画像やそれに依存するグラフの保持には Materialize を使います。
        /// コールバック中はソースを変更できません。</remarks>
        ColorStatus UseOutput(ColorOutputAction action, ColorUpdateId? expected = null);
    }
}
