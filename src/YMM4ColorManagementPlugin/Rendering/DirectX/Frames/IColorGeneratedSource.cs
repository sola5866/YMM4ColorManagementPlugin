using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>標準 Update が生成した画像と、その画素の色・精度を結び付けます。</summary>
    public readonly record struct GeneratedColorOutput(ID2D1Image StandardImage, ColorImageInfo ImageInfo);

    /// <summary>図形・文字・立ち絵などの標準出力に対応する画像情報を発行します。</summary>
    public interface IColorGeneratedSource
    {
        /// <summary>標準 Update が完了した時点の出力を 0 件または 1 件返します。</summary>
        /// <remarks>
        /// 画像の所有者はソースです。次回 Update または破棄まで画像と情報を有効に保ちます。
        /// 画像は色定義が判明している数値 RGB とし、アルファ乗算済みか不透明であることを報告します。
        /// 描画なしの場合は 0 件を返し、単一画像を要求する YMM4 の標準出力には有効な空画像を返します。
        /// 透明な画素からなる有効な出力の場合は画像を 1 件返します。
        /// </remarks>
        IReadOnlyList<GeneratedColorOutput> ColorOutputs { get; }
    }
}
