using YMM4ColorManagementPlugin.PluginApi.Frames;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    // 出力と所有スロットの対応だけを表す。画素の受理、スナップショット、FP16 面、
    // GPU の評価権限は提供しない。出力は利用終了までこのスロットを保持する。
    internal sealed class DirectXCstOwnedGraph(ID2D1Image graph, ColorFrameInfo header, Func<bool> isCurrent)
    {
        private readonly nint graphIdentity = graph.NativePointer;
        internal bool Matches(ColorFrameInfo h, ID2D1Image image)
            => isCurrent() && graphIdentity != 0 && image.NativePointer == graphIdentity
                && h.Frame == header.Frame && h.Context == header.Context
                && h.Stage == FrameStage.CanonicalWorking && h.PixelEncoding.IsCanonical
                && h.PixelFormat == header.PixelFormat && h.Precision == header.Precision
                && h.IsPremultiplied == header.IsPremultiplied
                && h.SemanticBounds == header.SemanticBounds && h.DrawingBounds == header.DrawingBounds
                && h.LayoutBounds == header.LayoutBounds && h.RasterBounds == header.RasterBounds
                && h.Storage == header.Storage;
    }
}
