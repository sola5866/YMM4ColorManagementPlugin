using System.Buffers.Binary;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Metadata.Hdr
{
    /// <summary>HEVC のデコーダー構成に HDR の SEI を付与します。メディアサンプルやタイムスタンプは変更しません。</summary>
    internal static class HevcDecoderConfigurationHdrSeiWriter
    {
        internal static byte[] Append(ReadOnlySpan<byte> hvcc, HdrMetadata metadata)
        {
            metadata.Validate(true);
            if (hvcc.Length < 31 || !hvcc.Slice(4, 4).SequenceEqual("hvcC"u8) || hvcc[8] != 1)
            {
                throw new InvalidDataException("Unsupported HEVC decoder configuration.");
            }

            int arrays = hvcc[30], at = 31;
            for (int i = 0; i < arrays; i++)
            {
                if (hvcc.Length - at < 3)
                {
                    throw new InvalidDataException("Truncated HEVC array.");
                }

                int type = hvcc[at] & 63;
                if (type == 39)
                {
                    throw new InvalidDataException("Existing HEVC prefix SEI configuration cannot be overwritten.");
                }

                int n = BinaryPrimitives.ReadUInt16BigEndian(hvcc[(at + 1)..]);
                at += 3;
                for (int j = 0; j < n; j++)
                {
                    if (hvcc.Length - at < 2)
                    {
                        throw new InvalidDataException("Truncated HEVC NAL length.");
                    }

                    int size = BinaryPrimitives.ReadUInt16BigEndian(hvcc[at..]);
                    at += 2;
                    if (size < 2 || size > hvcc.Length - at)
                    {
                        throw new InvalidDataException("Invalid HEVC NAL size.");
                    }

                    at += size;
                }
            }
            if (at != hvcc.Length || arrays == 255)
            {
                throw new InvalidDataException("Invalid HEVC configuration arrays.");
            }

            using var rbsp = new MemoryStream();
            void U16(double value, double scale = 1)
            {
                Span<byte> bytes = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(bytes, checked((ushort)Math.Round(value * scale, MidpointRounding.AwayFromZero)));
                rbsp.Write(bytes);
            }
            void U32(double value, double scale = 1)
            {
                Span<byte> bytes = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(bytes, checked((uint)Math.Round(value * scale, MidpointRounding.AwayFromZero)));
                rbsp.Write(bytes);
            }
            if (metadata.Mastering is { } mastering)
            {
                rbsp.WriteByte(137);
                rbsp.WriteByte(24);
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
                rbsp.WriteByte(144);
                rbsp.WriteByte(4);
                U16(maxCll);
                U16(metadata.MaxFall!.Value);
            }
            rbsp.WriteByte(0x80);
            using var nal = new MemoryStream();
            nal.Write([0x4e, 0x01]);
            int zeros = 0;
            foreach (byte value in rbsp.ToArray())
            {
                if (zeros == 2 && value <= 3)
                {
                    nal.WriteByte(3);
                    zeros = 0;
                }
                nal.WriteByte(value);
                zeros = value == 0 ? zeros + 1 : 0;
            }
            byte[] payload = nal.ToArray();
            var result = new byte[checked(hvcc.Length + 5 + payload.Length)];
            hvcc.CopyTo(result);
            BinaryPrimitives.WriteUInt32BigEndian(result, checked((uint)result.Length));
            result[30] = checked((byte)(arrays + 1));
            result[at++] = 0x27;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(at), 1);
            at += 2;
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(at), checked((ushort)payload.Length));
            at += 2;
            payload.CopyTo(result.AsSpan(at));
            return result;
        }
    }
}
