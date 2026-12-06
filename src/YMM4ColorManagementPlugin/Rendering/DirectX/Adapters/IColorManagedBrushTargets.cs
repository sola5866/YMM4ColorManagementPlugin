using YMM4ColorManagementPlugin.PluginApi.Color;
using YukkuriMovieMaker.Plugin.Brush;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>標準のブラシラッパーを所有する親が利用できる、任意のホストサービスです。</summary>
    internal interface IColorManagedBrushTargets
    {
        /// <summary>ラッパーの最初の Update より前に、親の描画色を登録します。
        /// 出力先の色または配置白が変わった場合は再登録します。</summary>
        bool SetBrushTarget(IBrushSource wrapper, ResolvedRgbColor targetColor, double sdrPlacementWhiteNits);
    }

    /// <summary>YMM4 が実際に選んだブラシソースで利用できる任意の契約です。</summary>
    internal interface IColorManagedBrushSource
    {
        /// <summary>選択されたソースの次回の標準 Update より前に、変更後の描画色を受け取ります。</summary>
        void SetDrawingColor(ResolvedRgbColor targetColor, double sdrPlacementWhiteNits);
    }
}
