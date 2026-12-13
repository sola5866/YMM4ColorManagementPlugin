using System.Globalization;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;

namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    /// <summary>一回の観測で確定した表示状態とモニタープロファイルを保持します。</summary>
    internal sealed record WindowsDisplayObservation(
        PreviewDisplaySnapshot Snapshot,
        MonitorColorProfileDescriptor? MonitorProfile)
    {
        // 値が同じ場合でも、無効化後に完了した観測を公開時の改訂番号で区別する。
        internal long InvalidationRevision
        {
            get; init;
        }
        internal const string PendingReason = "display-observation-pending";

        // NumberFormat は、キャッシュに当たった場合も既存の識別キーを同じ形式で作るために保持する。
        // 書式には観測を取得した時点のカルチャを使う。
        internal NumberFormatInfo NumberFormat
        {
            get; init;
        } = NumberFormatInfo.ReadOnly(
            (NumberFormatInfo)CultureInfo.CurrentCulture.NumberFormat.Clone());
    }
}
