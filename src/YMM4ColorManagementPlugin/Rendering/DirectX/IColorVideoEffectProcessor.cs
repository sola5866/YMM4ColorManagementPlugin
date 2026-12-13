using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>標準画像出力に対応する色情報を発行します。</summary>
    /// <remarks>動画ファイルソースでは標準 Update、静止画プラグインでは標準 CreateBitmap の結果を報告します。
    /// ファイル用の静止画ビットマップは、標準ファクトリーへ返した後に変更しません。</remarks>
    public interface IColorImageOutput
    {
        /// <summary>現在の更新で発行した出力状態と、画像がある場合の色情報を返します。</summary>
        ColorOutputInfo OutputColor { get; }
    }

    /// <summary>YMM4 の標準 SetInput、Update、Output を通じて色付き画像を処理します。</summary>
    /// <remarks>
    /// Update が成功して画像を発行したときは、標準 Output と OutputColor が同じ更新を指します。
    /// 描画なしの場合、標準 Output には YMM4 が接続できる有効な空画像を返します。
    /// </remarks>
    public interface IColorVideoEffectProcessor : IVideoEffectProcessor, IColorImageOutput
    {
        /// <summary>入力として受け付ける色定義の種類です。</summary>
        ColorInputKinds InputKinds { get; }

        /// <summary>標準 Update の直前にホストが設定します。null は文脈がない標準更新を表します。</summary>
        /// <remarks>設定されるたびに前回の OutputColor を未発行に戻します。</remarks>
        ColorEffectContext? ColorContext { set; }
    }
}
