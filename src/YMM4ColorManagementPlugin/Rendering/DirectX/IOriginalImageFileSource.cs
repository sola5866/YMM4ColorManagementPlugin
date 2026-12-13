using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>標準画像の生成時に、同じ取得から高精度の原画と標準画像を作れる静止画入力です。</summary>
    public interface IOriginalImageFileSource : IImageFileSourcePlugin
    {
        /// <summary>成功時はホストが原画を検証し、標準画像とカラー処理に使ってから Dispose します。
        /// 取得できない場合は image を null にして false を返すと、通常の CreateBitmap が呼ばれます。
        /// 取消時は発行側が途中の資源を解放し、OperationCanceledException を送出します。</summary>
        /// <exception cref="OriginalImageRequiresStandardDecoderException">標準デコーダーに委ねる必要がある画像です。</exception>
        bool TryAcquireOriginalImage(OriginalImageReadRequest request, out IOriginalImageLease? image);
    }

    /// <summary>YMM4 標準 WIC のビットマップにも対応する原画を提供できる入力です。
    /// 標準 WIC が先に選択された場合に限り、ホストがこの契約を持つ入力へ優先順に問い合わせます。
    /// 同じファイルの同じフレーム、向き、寸法、アルファを保証できない場合は false を返してください。
    /// 標本、プロファイル、所有権は通常の原画と同じ検証を受けます。</summary>
    public interface IStandardWicOriginalImageSource : IOriginalImageFileSource
    {
    }
}
