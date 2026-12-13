using YMM4ColorManagementPlugin.PluginApi.Frames;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>Attach したタイムラインから、呼び出し側が描画を開始・終了するための借用を取得します。</summary>
    public interface IExternalColorDrawing
    {
        ColorStatus CheckAccess();
        ColorResult<IExternalColorDrawScope> OpenExternalDraw(ColorUpdateId? expected = null);
    }

    /// <summary>一つの更新と描画セッションに対する所有スレッド上の借用です。</summary>
    /// <remarks>借りた画像や面は解放せず、このスコープの外へ持ち出さないでください。
    /// 描画ごとに BeginSubmission と ReportEndDraw を呼び、最後の EndDraw 後に Finish します。
    /// Present はこのスコープの外で行います。</remarks>
    public interface IExternalColorDrawScope : IDisposable
    {
        ColorTimelineInfo Timeline { get; }
        ColorStatus UseOutput(ColorOutputAction action);

        /// <summary>この更新で更新済みの変換ノード、または元画像から派生した画像を最終描画まで保持します。</summary>
        ID2D1Image TrackImage(IColorTransformNode transform);
        ID2D1Image TrackImage(ID2D1Image image);

        /// <summary>線形 BT.2020、D65、白 100 nit の乗算済み RGB を借ります。NaN の成分は寄与しません。</summary>
        ID2D1Image DecodeLinearBt2020();

        /// <summary>キャンバスと同じ大きさの中間面を一枚借ります。RGBA16F または RGBA32F を指定します。</summary>
        ID2D1Bitmap1 AcquireIntermediateTarget(PixelFormat format);

        /// <summary>依存資源の返却処理を登録します。引数が true なら再利用せず隔離してください。</summary>
        void TrackRetirement(Action<bool> retire);

        /// <summary>各描画で実際の Target を設定してから、借用画像を初めて提出する直前に呼びます。</summary>
        void BeginSubmission(ID2D1DeviceContext context);

        /// <summary>直近の提出に対する EndDraw の実際の戻り値を通知します。</summary>
        void ReportEndDraw(Result result);

        /// <summary>借用を閉じます。未提出なら Cancelled、提出結果が不明なら隔離して Failed を返します。</summary>
        ColorStatus Finish();
    }
}
