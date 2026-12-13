using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>タイムラインの標準出力を外部の描画ループで使う場合に、ホストから取得できる任意の契約です。</summary>
    public interface IColorTimelineUpdates
    {
        /// <summary>標準出力を描画開始前に取得できる利用者を、ホストに一つだけ登録します。</summary>
        /// <param name="prepare">ルート更新中に所有スレッドで呼びます。このソースの今回の更新を使う全ての描画で、
        /// 必要な Output を BeginDraw より前に取得できる場合だけ true を返してください。
        /// ここで Attach できますが、更新中の画像の取得はできません。</param>
        /// <param name="sourceClosing">ソースの破棄時に、そのソースに結び付けた資源を解放します。</param>
        /// <param name="playerClosing">プレーヤーの破棄時に、そのインスタンスを識別子として通知します。</param>
        /// <param name="prepareLinearDecode">今回の作業色から線形 RGB への復号を事前に準備する場合は true です。</param>
        /// <returns>以後の通知と遅延を解除する登録です。解除時も既に引き受けた更新は描画開始前に処理してください。</returns>
        IDisposable RegisterPreDrawReader(Func<ITimelineSource, IGraphicsDevicesAndContext, bool> prepare,
            Action<ITimelineSource> sourceClosing, Action<object> playerClosing, bool prepareLinearDecode = false);

        /// <summary>同じソースと描画環境の最新の作業色が既定の sRGB と確認できた場合だけ true を返します。</summary>
        bool IsCurrentSrgb(ITimelineSource source, ID2D1DeviceContext context);
    }
}
