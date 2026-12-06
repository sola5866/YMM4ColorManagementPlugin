using System.Buffers.Binary;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Metadata.Hdr
{
    /// <summary>マスタリング表示とコンテンツ輝度のメタデータを、MP4 のサンプルエントリーの子ボックスに書き込みます。</summary>
    internal static class Mp4HdrMetadataWriter
    {
        internal static byte[] Write(HdrMetadata metadata)
        {
            metadata.Validate(true);
            using var buffer = new MemoryStream();
            void U16(double value, double scale = 1)
            {
                Span<byte> bytes = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)Math.Round(value * scale, MidpointRounding.AwayFromZero)));
                buffer.Write(bytes);
            }
            void U32(double value, double scale = 1)
            {
                Span<byte> bytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bytes, checked((uint)Math.Round(value * scale, MidpointRounding.AwayFromZero)));
                buffer.Write(bytes);
            }
            if (metadata.Mastering is { } mastering)
            {
                U32(32);
                buffer.Write("mdcv"u8);
                foreach (var xy in new[] { mastering.Green, mastering.Blue, mastering.Red, mastering.White })
                {
                    U16(xy.X, 50000);
                    U16(xy.Y, 50000);
                }
                U32(mastering.MaximumNits, 10000);
                U32(mastering.MinimumNits, 10000);
            }
            if (metadata.MaxCll is { } maxCll)
            {
                U32(12);
                buffer.Write("clli"u8);
                U16(maxCll);
                U16(metadata.MaxFall!.Value);
            }
            return buffer.ToArray();
        }
    }
}
