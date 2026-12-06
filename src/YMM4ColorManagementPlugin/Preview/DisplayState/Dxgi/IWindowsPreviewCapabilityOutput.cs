// DXGI 出力のデスクトップ上の識別情報を読み、対象が一致した出力から詳細な表示能力を取得する。
namespace YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi
{
    internal interface IWindowsDisplayCapabilityOutput : IDisposable
    {
        (IntPtr Monitor, string DeviceName, bool AttachedToDesktop) ReadIdentity();
        WindowsDisplayOutputDescription Read();
    }
}
