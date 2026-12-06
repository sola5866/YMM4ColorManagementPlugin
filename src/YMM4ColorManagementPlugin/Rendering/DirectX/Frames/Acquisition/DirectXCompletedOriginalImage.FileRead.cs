// 読み取りごとに完了済み原画の独立参照を保持する。読み取りの生成に失敗した場合は最初の参照を返す。
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Acquisition
{
    internal sealed partial class DirectXCompletedOriginalImage
    {
        internal IGpuRgbRead CreateFileRead(ResolvedRgbColor color)
        {
            var first = new FileBitmapRetention(Retain());
            try
            {
                return new DirectXFileBitmapRead(Current.Context, color, first, () => new FileBitmapRetention(first.Image.Retain()),
                    IccApplied ? ColorOrigin.Known : ColorOrigin.Assumed);
            }
            catch
            {
                first.Dispose();
                throw;
            }
        }

        private sealed class FileBitmapRetention(DirectXCompletedOriginalImage image) : IRetainedFileRgbBitmap
        {
            internal DirectXCompletedOriginalImage Image { get; } = image;
            public ID2D1Bitmap1 Bitmap => Image.BorrowBitmap();
            public void Dispose() => Image.Dispose();
            public void Abandon() => Image.Isolate();
        }
    }
}
