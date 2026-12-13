using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>標準の YMM4 動画ソースを選択した呼び出し側が利用できる任意のサービスです。</summary>
    internal interface IColorManagedSourceReads
    {
        bool TryAttach(ITimelineSource source, out IColorManagedSourceReader? reader);
    }

    /// <summary>標準ソースは呼び出し側が所有し、ソースより先にリーダーを破棄します。</summary>
    internal interface IColorManagedSourceReader : IDisposable
    {
        /// <summary>
        /// 選択済みソースの標準 Update を一度呼び、その更新の画像と色を借りる。
        /// 独立したソースを読むときは TryAttach を呼んだスレッドを使う。
        /// ブラシは、選択した子シーンのReaderを自身の親の描画だけに使う。
        /// 次の更新までに借用を返す。親の更新中に借りた画像は、そのコールバック中に使う。
        /// </summary>
        IGpuRgbRead UpdateAndAcquire(TimeSpan time, TimelineSourceUsage usage);
    }

    /// <summary>
    /// 取得したスレッドと画像を生成した描画デバイスで使う。
    /// 借用を返す前に、その画像を使う描画命令を記録する。
    /// 親の更新中に借りた場合は、親の描画完了までホストが参照を保持する。
    /// 独立した借用は、描画命令をGPUへ送った後で返す。
    /// </summary>
    internal interface IGpuRgbRead : IDisposable
    {
        /// <summary>画像の借用はこの読み取りを返却するまで有効です。呼び出し側は画像を直接破棄しません。</summary>
        ID2D1Image Image
        {
            get;
        }
        ResolvedRgbColor Color
        {
            get;
        }
    }
}
