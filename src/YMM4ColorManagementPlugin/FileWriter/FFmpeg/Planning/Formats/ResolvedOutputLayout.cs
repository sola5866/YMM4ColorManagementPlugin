using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Formats
{
    /// <summary>確定した出力寸法、量子化後の配置、エンコーダーに渡す格納形式を表します。</summary>
    internal sealed record ResolvedOutputLayout(
        int Width,
        int Height,
        int SignalBitDepth,
        string PixelFormat,
        string Range,
        string Matrix,
        string ChromaLocation,
        string SamplingPolicy,
        int ByteCount,
        OutputStorageDescriptor Storage)
    {
        internal static ResolvedOutputLayout Resolve(ResolvedEncodingPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var layout = plan.Layout;
            return new(
                layout.Width,
                layout.Height,
                layout.BitDepth,
                layout.PixelFormat,
                layout.Range,
                layout.Matrix,
                layout.ChromaLocation,
                layout.SamplingPolicy,
                layout.ByteCount,
                OutputStorageDescriptor.Resolve(plan));
        }
    }
}
