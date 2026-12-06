namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    /// <summary>
    /// Windows の表示情報と、現在有効なモニタープロファイルの識別情報をまとめます。
    /// 利用側には確定した不変の観測結果を渡します。
    /// 表示経路の組み立てはフレームの提示側が担当します。
    /// </summary>
    internal interface IWindowsDisplaySnapshotProvider
    {
        // 観測済みの結果だけを読み出す。Windows、ICC、DXGI への取得処理は Observe で行う。
        WindowsDisplayObservation ReadLatest(IntPtr hwnd);
        WindowsDisplayObservation Observe(IntPtr hwnd, bool force = false);
        void Register(IntPtr hwnd);
        void Invalidate();
        void Remove(IntPtr hwnd);
    }
}
