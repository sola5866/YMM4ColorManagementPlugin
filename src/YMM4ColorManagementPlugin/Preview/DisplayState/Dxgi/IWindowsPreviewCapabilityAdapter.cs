// ソースアダプターを LUID で識別し、DXGI の照会処理が解放する出力ラッパーを列挙する。
namespace YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi
{
    internal interface IWindowsDisplayCapabilityAdapter : IDisposable
    {
        long Luid
        {
            get;
        }
        IEnumerable<IWindowsDisplayCapabilityOutput> EnumerateOutputs();
    }
}
