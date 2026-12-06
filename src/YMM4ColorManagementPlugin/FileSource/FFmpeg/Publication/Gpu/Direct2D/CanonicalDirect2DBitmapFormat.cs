using PixelFormat = Vortice.DCommon.PixelFormat;
// Canonicalフレームを表示するDirect2Dビットマップ形式を定義する。
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.Direct2D
{
    internal static class CanonicalDirect2DBitmapFormat
    {
        internal static BitmapProperties1 CreateProperties(Format format = Format.R32G32B32A32_Float) => new(
            new PixelFormat(format, Vortice.DCommon.AlphaMode.Premultiplied),
            96,
            96,
            BitmapOptions.None);
    }
}
