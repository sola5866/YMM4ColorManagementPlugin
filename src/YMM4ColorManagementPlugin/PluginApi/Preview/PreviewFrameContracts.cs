using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Preview
{
    /// <summary>実際の画素を表します。表示アダプターが sRGB として解釈する方法とは独立しています。</summary>
    internal sealed record PreviewColorDescription(ColorEncoding Encoding, PixelEncoding Pixels);
    /// <summary>提示側の現在の読取りスコープに対するオプション機能です。所有者のスレッドでだけ使えます。</summary>
    internal interface IPreviewFrameAccess
    {
        /// <summary>null は同時参照数に固定の上限がない状態を表します。正の値は発行元バックエンドの上限で、
        /// ゼロと負の値は無効です。
        /// この値によってバックエンドの可用性が保証されたり、発行元のスコープが延長されたりすることはありません。</summary>
        int? MaximumInputViews
        {
            get;
        }
    }
}
