using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>標準 Update が生成した一枚の画像と、その画素の借用を結び付けます。</summary>
    public readonly record struct GeneratedColorOutput(ID2D1Image StandardImage, FrameLease Frame);

    /// <summary>標準 Update の完了後に 0 件または 1 件を返し、次回更新まで各借用を保持します。</summary>
    public interface IColorGeneratedSource
    {
        IReadOnlyList<GeneratedColorOutput> ColorOutputs { get; }
    }

    /// <summary>親の描画条件を標準ブラシの更新前に受け取ります。</summary>
    public interface IColorBrushSource
    {
        void SetDrawingColorSpace(SceneDrawingColor target);

        /// <summary>標準 Brush が参照する借用です。親は採用時に保持し、描画完了時に返します。</summary>
        FrameLease? DrawingFrame => null;
    }

    /// <summary>両枝をそろえた作業色を、標準トランジションの更新前に受け取ります。</summary>
    public interface IColorTransitionSource
    {
        void SetWorkingColorSpace(SceneDrawingColor target);
    }
}
