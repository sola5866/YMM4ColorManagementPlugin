namespace YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi
{
    // 列挙で得た各ラッパーは、照会処理が所有権を受け取って解放する。
    // ネイティブのファクトリー、アダプター、出力は観測層で扱い、利用側には読み取った値を渡す。
    internal interface IWindowsDisplayCapabilityFactory : IDisposable
    {
        bool IsCurrent
        {
            get;
        }
        IEnumerable<IWindowsDisplayCapabilityAdapter> EnumerateAdapters();
    }
}
