namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal static class ManagedPresentationPolicy
    {
        internal static readonly ManagedPresentationDecide Decide = Select;

        // 同じネイティブ Draw で観測した表示状態と描画先から提示方法を決める。
        // カラーマネジメント表示が無効か、表示状態を確定できず配信も成立しない場合は標準描画先に戻す。
        // カラーマネジメント表示を維持する場合は、実際の表面形式または色タグが選択結果と異なるときに描画先を作り直す。
        private static (bool RestoreStock, bool Recreate, bool DrawNativeGraph) Select(
            bool colorEnabled, bool available, bool unknown, bool targetMatches, bool scRgb, bool hasNativeFrame)
        {
            bool restore = !colorEnabled || !available && unknown;
            return (restore, !restore && !targetMatches, !restore && scRgb && hasNativeFrame);
        }
    }

}
