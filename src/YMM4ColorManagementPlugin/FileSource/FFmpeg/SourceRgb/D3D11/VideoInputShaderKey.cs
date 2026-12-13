namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Gpu.D3D11.Shaders
{
    // 5 種類のレイアウトの資源名を生成側と共有する。
    internal static class VideoInputShaderKey
    {
        internal const string DecodedSemiPlanar = "decoded-semiplanar";
        internal const string DecodedPackedYuv = "decoded-packed-yuv";
        internal const string DecodedPackedRgb = "decoded-packed-rgb";
        internal const string DecodedPlanarYuv = "decoded-planar-yuv";
        internal const string DecodedPlanarRgb = "decoded-planar-rgb";
    }
}
