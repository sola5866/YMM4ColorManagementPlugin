namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Formats
{
    /// <summary>GPU 側の DWORD 境界と、FFmpeg に渡す隙間のない配置をバイト単位で対応付けます。</summary>
    internal readonly record struct PackedPlane(int GpuOffset, int PackedOffset, int ValidBytes, int AllocatedBytes);

    internal sealed class PackedBufferLayout
    {
        internal IReadOnlyList<PackedPlane> Planes { get; }
        internal int ValidBytes { get; }
        internal int AllocatedBytes { get; }

        private PackedBufferLayout(int expectedBytes, params int[] lengths)
        {
            var planes = new PackedPlane[lengths.Length];
            checked
            {
                for (int i = 0; i < lengths.Length; i++)
                {
                    int valid = lengths[i];
                    int allocated = (valid + 3) & ~3;
                    planes[i] = new(AllocatedBytes, ValidBytes, valid, allocated);
                    ValidBytes += valid;
                    AllocatedBytes += allocated;
                }
            }

            if (ValidBytes != expectedBytes)
            {
                throw new FormatException("Packed buffer size differs from the encoder input size.");
            }

            Planes = Array.AsReadOnly(planes);
        }

        internal static PackedBufferLayout Create(ResolvedOutputLayout layout)
        {
            var storage = layout.Storage;
            if (layout.Width <= 0 || layout.Height <= 0 ||
                layout.Width % storage.WidthMultiple != 0 || layout.Height % storage.HeightMultiple != 0)
            {
                throw new FormatException("Invalid dimensions for the selected packing format.");
            }

            checked
            {
                int first = layout.Width * layout.Height * (storage.StorageBitsPerSample / 8);
                int chroma = first / storage.WidthMultiple / storage.HeightMultiple;
                return storage.PlaneLayout switch
                {
                    "packed" => new(layout.ByteCount, first * 3),
                    "semi-planar" => new(layout.ByteCount, first, chroma * 2),
                    "planar" => new(layout.ByteCount, first, chroma, chroma),
                    _ => throw new FormatException("Unknown packing layout."),
                };
            }
        }
    }
}
