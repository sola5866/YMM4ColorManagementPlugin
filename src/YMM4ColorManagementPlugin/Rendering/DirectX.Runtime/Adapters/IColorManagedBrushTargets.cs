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
}
