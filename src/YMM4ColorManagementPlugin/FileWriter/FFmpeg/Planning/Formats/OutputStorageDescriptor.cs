using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Formats
{
    /// <summary>選択されたエンコーダーに渡すバイト列の形式を表します。実行資源を保持しません。</summary>
    internal sealed record OutputStorageDescriptor(
        string PixelFormat,
        int SignalBitDepth,
        int StorageBitsPerSample,
        string PlaneLayout,
        string ChromaSubsampling,
        string SampleAlignment,
        int UnusedLowBits,
        int WidthMultiple,
        int HeightMultiple)
    {
        internal static OutputStorageDescriptor Resolve(ResolvedEncodingPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var layout = plan.Layout;
            layout.Validate();
            var subsampling = layout.PixelFormat switch
            {
                "yuv420" => "4:2:0",
                "yuv422" => "4:2:2",
                _ => "4:4:4",
            };
            OutputStorageDescriptor descriptor = plan.InputPixelFormat switch
            {
                "nv12" => new("nv12", 8, 8, "semi-planar", "4:2:0", "lsb", 0, 2, 2),
                "p010le" => new("p010le", 10, 16, "semi-planar", "4:2:0", "msb", 6, 2, 2),
                "rgb24" => new("rgb24", 8, 8, "packed", "4:4:4", "lsb", 0, 1, 1),
                _ when plan.InputPixelFormat == layout.PlanarPixelFormat => new(
                    plan.InputPixelFormat,
                    layout.BitDepth,
                    layout.BytesPerSample * 8,
                    "planar",
                    subsampling,
                    "lsb",
                    0,
                    layout.HorizontalSubsampling,
                    layout.VerticalSubsampling),
                _ => throw new FormatException("Unsupported encoder input storage."),
            };
            if (layout.Width % descriptor.WidthMultiple != 0 || layout.Height % descriptor.HeightMultiple != 0)
            {
                throw new FormatException("Encoder input storage dimensions violate the packing constraints.");
            }

            return descriptor;
        }
    }
}
