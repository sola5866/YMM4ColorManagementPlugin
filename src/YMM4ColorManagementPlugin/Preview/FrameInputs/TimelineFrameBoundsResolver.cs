using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal readonly record struct TimelineFrameBounds(int Width, int Height)
    {
        internal bool IsValid => Width > 0 && Height > 0;
    }

    internal static class TimelineFrameBoundsResolver
    {
        internal static TimelineFrameBounds Resolve(int width, int height) => new(width, height);
        // 表示用の中間ビットマップを実体化するときは、整数画素位置を原点にそろえる。
        // ネイティブのシーン入出力では描画中心を基準とする座標を維持する。
        internal static System.Numerics.Vector4 DeliveryCrop(TimelineFrameBounds bounds) => bounds.IsValid
            ? new(-(bounds.Width / 2), -(bounds.Height / 2), bounds.Width - bounds.Width / 2, bounds.Height - bounds.Height / 2)
            : System.Numerics.Vector4.Zero;
    }
}
