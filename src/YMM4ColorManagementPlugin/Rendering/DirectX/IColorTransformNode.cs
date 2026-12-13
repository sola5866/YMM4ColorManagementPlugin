using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>一つの描画セッションに属する遅延 Direct2D 色変換です。</summary>
    /// <remarks>
    /// 現在のグラフを評価し終えてから入力や計画を変更します。
    /// Direct2D のファクトリーがマルチスレッド保護を提供する場合は、直列化された更新を異なるスレッドから実行できます。
    /// それ以外の場合、描画セッションのスレッドで操作します。
    /// グラフでは乗算済みアルファと不透明入力を扱います。
    /// </remarks>
    public interface IColorTransformNode : IDisposable
    {
        /// <summary>変換結果を表す借用画像です。呼び出し側は解放しません。</summary>
        /// <remarks>成功した Update の後から、次の変更開始またはデバイス失効まで画素を評価できます。</remarks>
        ID2D1Image Output { get; }

        /// <summary>入力と計画を接続し、成功した更新の出力色情報を返します。</summary>
        ColorResult<ColorImageInfo> Update(ID2D1Image input, in ColorGraphInfo info, ColorTransformPlan plan,
            ColorConversionConditions conditions = default);

        /// <summary>入力の接続を外し、現在の出力を失効させます。</summary>
        void ClearInput();
    }
}
