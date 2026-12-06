using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.FileRgb
{
    // FFmpegの標準ソースとRGB読取りが共有する、数値の色タグを読み取る。
    internal static class FfmpegFileRgbColor
    {
        internal static ColorPrimaries ReadPrimaries(int v) => v switch { 1 => ColorPrimaries.Bt709, 2 => ColorPrimaries.Bt2020, 3 => ColorPrimaries.Smpte170M, 4 => ColorPrimaries.Bt470Bg, _ => ColorPrimaries.Unknown };
        internal static ColorTransfer ReadTransfer(int v) => v switch { 1 => ColorTransfer.Bt709, 2 => ColorTransfer.Pq, 3 => ColorTransfer.Hlg, 4 => ColorTransfer.Smpte170M, 5 => ColorTransfer.Srgb, _ => ColorTransfer.Unknown };
    }
}
