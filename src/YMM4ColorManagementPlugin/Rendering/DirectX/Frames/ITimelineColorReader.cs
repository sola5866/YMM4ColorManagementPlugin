using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>標準 Update が発行したタイムライン画像を同じ描画セッションで取得します。</summary>
    public interface ITimelineColorReader : IDisposable
    {
        ColorResult<FrameLease> TryAcquireUpdated(TimelineRgbSpace space = TimelineRgbSpace.Timeline,
            ColorUpdateId? expected = null);

        ColorResult<ColorManagedBitmap> RenderBitmap(TimelineRgbSpace space,
            PixelFormat pixelFormat = PixelFormat.Bgra8Unorm,
            BitmapBackground background = BitmapBackground.StandardBlack, ColorUpdateId? expected = null);
    }
}
