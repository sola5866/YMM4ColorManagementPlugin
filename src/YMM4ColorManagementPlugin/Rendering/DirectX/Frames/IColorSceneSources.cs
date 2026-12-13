using YukkuriMovieMaker.Plugin.Brush;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>親の描画条件を標準ブラシの更新前に受け取ります。</summary>
    public interface IColorBrushSource : IBrushSource
    {
        void SetDrawingColorSpace(SceneDrawingColor target);
    }

    /// <summary>両枝をそろえた作業色を、標準トランジションの更新前に受け取ります。</summary>
    public interface IColorTransitionSource : ITransitionSource
    {
        void SetWorkingColorSpace(SceneDrawingColor target);
    }
}
