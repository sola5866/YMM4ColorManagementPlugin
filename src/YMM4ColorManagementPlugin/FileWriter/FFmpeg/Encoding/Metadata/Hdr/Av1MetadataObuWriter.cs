using System.Buffers.Binary;
using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Metadata.Hdr
{
    /// <summary>AV1 のメタデータ OBU を組み立てます。HEVC の SEI や MP4 コンテナーの量子化とは独立しています。</summary>
    internal static class Av1MetadataObuWriter
    {
        internal static byte[] Write(HdrMetadata metadata)
        {
            metadata.Validate(true);
            using var stream = new MemoryStream();
            void U16(double value, int scale)
            {
                double raw = Math.Round(value * scale, MidpointRounding.AwayFromZero);
                if (raw > ushort.MaxValue || raw < 0)
                {
                    throw new FormatException("AV1 metadata exceeds its 16-bit representation.");
                }

                ushort n = (ushort)raw;
                if (value > 0 && n == 0)
                {
                    throw new FormatException("AV1 metadata disappears after quantization.");
                }

                Span<byte> b = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(b, n);
                stream.Write(b);
            }
            void U32(double value, int scale)
            {
                uint n = checked((uint)Math.Round(value * scale, MidpointRounding.AwayFromZero));
                if (value > 0 && n == 0)
                {
                    throw new FormatException("AV1 metadata disappears after quantization.");
                }

                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(b, n);
                stream.Write(b);
            }
            if (metadata.MaxCll is { } cll)
            {
                stream.Write([0x2a, 6, 1]);
                U16(cll, 1);
                U16(metadata.MaxFall!.Value, 1);
                stream.WriteByte(0x80);
            }
            if (metadata.Mastering is { } m)
            {
                stream.Write([0x2a, 26, 2]);
                foreach (var xy in new[] { m.Red, m.Green, m.Blue, m.White })
                {
                    if (Math.Round(xy.X * 65536, MidpointRounding.AwayFromZero) + Math.Round(xy.Y * 65536, MidpointRounding.AwayFromZero) > 65536)
                    {
                        throw new FormatException("AV1 xy exceeds its triangle after quantization.");
                    }

                    U16(xy.X, 65536);
                    U16(xy.Y, 65536);
                }
                uint max = checked((uint)Math.Round(m.MaximumNits * 256, MidpointRounding.AwayFromZero)), min = checked((uint)Math.Round(m.MinimumNits * 16384, MidpointRounding.AwayFromZero));
                if ((ulong)max * 64 <= min)
                {
                    throw new FormatException("AV1 mastering range collapses after quantization.");
                }

                U32(m.MaximumNits, 256);
                U32(m.MinimumNits, 16384);
                stream.WriteByte(0x80);
            }
            return stream.ToArray();
        }
        internal static string SvtParameters(HdrMetadata metadata)
        {
            _ = Write(metadata);
            string Q(double value, int scale) => (Math.Round(value * scale, MidpointRounding.AwayFromZero) / scale).ToString("G17", CultureInfo.InvariantCulture);
            string XY(Chromaticity p) => Q(p.X, 65536) + "," + Q(p.Y, 65536);
            var values = new List<string>();
            if (metadata.Mastering is { } m)
            {
                values.Add($"mastering-display=G({XY(m.Green)})B({XY(m.Blue)})R({XY(m.Red)})WP({XY(m.White)})L({Q(m.MaximumNits, 256)},{Q(m.MinimumNits, 16384)})");
            }

            if (metadata.MaxCll is { } cll)
            {
                values.Add($"content-light={cll},{metadata.MaxFall}");
            }

            return string.Join(':', values);
        }
        internal static byte[] Normalize(ReadOnlySpan<byte> input, HdrMetadata metadata, bool allowFinalWithoutSize = false)
        {
            using var result = new MemoryStream();
            new Normalizer(metadata).WriteTo(result, input, allowFinalWithoutSize);
            return result.ToArray();
        }

        /// <summary>同じ出力内で量子化済みの OBU を共有し、各サンプルを直接出力へ書きます。</summary>
        internal sealed class Normalizer
        {
            private readonly byte[] requested;
            private readonly Dictionary<ulong, byte[]> desired;

            internal Normalizer(HdrMetadata metadata)
            {
                requested = Write(metadata);
                desired = Read(requested).ToDictionary(x => x.MetadataType, x => SemanticPayload(requested, x));
            }

            internal void WriteTo(Stream result, ReadOnlySpan<byte> input, bool allowFinalWithoutSize)
            {
                var obus = Read(input, allowFinalWithoutSize);
                WriteNormalized(result, input, obus, requested, desired);
            }
        }

        private static void WriteNormalized(Stream result, ReadOnlySpan<byte> input, List<Obu> obus, byte[] requested, Dictionary<ulong, byte[]> desired)
        {
            bool inserted = false;
            foreach (var obu in obus)
            {
                if (obu.MetadataType is 1 or 2)
                {
                    if (!desired.TryGetValue(obu.MetadataType, out var expected) || !SemanticPayload(input, obu).AsSpan().SequenceEqual(expected))
                    {
                        throw new InvalidDataException("Conflicting AV1 static HDR metadata.");
                    }

                    continue; // 同一のメタデータの反復はデコーダー構成または各サンプル内で整理する。異なるサンプルの間ではまとめない。
                }
                if (!inserted && obu.Type is 3 or 6 or 7)
                {
                    result.Write(requested);
                    inserted = true;
                }
                if ((input[obu.Start] & 2) != 0)
                {
                    result.Write(input.Slice(obu.Start, obu.Length));
                }
                else
                {
                    result.WriteByte((byte)(input[obu.Start] | 2));
                    if ((input[obu.Start] & 4) != 0)
                    {
                        result.WriteByte(input[obu.Start + 1]);
                    }

                    uint size = checked((uint)obu.PayloadLength);
                    do
                    {
                        byte b = (byte)(size & 127);
                        size >>= 7;
                        result.WriteByte((byte)(b | (size == 0 ? 0 : 128)));
                    } while (size != 0);
                    result.Write(input.Slice(obu.Payload, obu.PayloadLength));
                }
            }
            if (!inserted)
            {
                result.Write(requested);
            }

        }
        internal static void VerifyRaw(string path, HdrMetadata metadata, CancellationToken cancellation)
        {
            using var source = File.OpenRead(path);
            VerifyRaw(source, metadata, cancellation);
        }
        internal static void VerifyRaw(Stream source, HdrMetadata metadata, CancellationToken cancellation)
        {
            try
            {
                VerifyRawCore(source, metadata, cancellation);
            }
            catch (EndOfStreamException) when (cancellation.IsCancellationRequested) { throw new OperationCanceledException(cancellation); }
        }
        private static void VerifyRawCore(Stream source, HdrMetadata metadata, CancellationToken cancellation)
        {
            byte[] expected = Write(metadata);
            var desired = Read(expected).ToDictionary(x => x.MetadataType, x => SemanticPayload(expected, x));
            var seen = new HashSet<ulong>();
            byte[] lengthBytes = new byte[8], skip = new byte[65536];
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int h = source.ReadByte();
                cancellation.ThrowIfCancellationRequested();
                if (h < 0)
                {
                    break;
                }

                if ((h & 0x83) != 2)
                {
                    throw new InvalidDataException("Invalid raw AV1 OBU header.");
                }

                int type = (h >> 3) & 15;
                int extension = -1;
                if ((h & 4) != 0)
                {
                    extension = source.ReadByte();
                    if (extension < 0)
                    {
                        throw new EndOfStreamException();
                    }

                    if ((extension & 7) != 0)
                    {
                        throw new InvalidDataException("Invalid raw AV1 extension.");
                    }
                }
                int n = 0;
                do
                {
                    if (n == 8)
                    {
                        throw new InvalidDataException("Oversized raw OBU leb128.");
                    }

                    int b = source.ReadByte();
                    if (b < 0)
                    {
                        throw new EndOfStreamException();
                    }

                    lengthBytes[n++] = (byte)b;
                } while ((lengthBytes[n - 1] & 128) != 0);
                int at = 0;
                long size = checked((long)Leb(lengthBytes.AsSpan(0, n), ref at));
                if (type == 5)
                {
                    if (size > 1024 * 1024)
                    {
                        throw new InvalidDataException("Oversized AV1 metadata.");
                    }

                    var payload = new byte[(int)size];
                    source.ReadExactly(payload);
                    int p = 0;
                    ulong kind = Leb(payload, ref p);
                    if (kind is 1 or 2)
                    {
                        int fields = kind == 1 ? 4 : 24;
                        ValidateTrailing(payload, p, fields);
                        if (extension >= 0 || !desired.TryGetValue(kind, out var value) || !payload.AsSpan(p, fields).SequenceEqual(value))
                        {
                            throw new InvalidDataException("Raw AV1 static metadata differs from its requested quantization or has a forbidden extension.");
                        }

                        seen.Add(kind);
                    }
                }
                else
                {
                    while (size > 0)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(size, skip.Length);
                        source.ReadExactly(skip.AsSpan(0, count));
                        size -= count;
                    }
                }
            }
            if (!seen.SetEquals(desired.Keys))
            {
                throw new InvalidDataException("Raw AV1 omitted requested static metadata.");
            }
        }
        private static byte[] SemanticPayload(ReadOnlySpan<byte> bytes, Obu obu)
        {
            int index = obu.Payload;
            _ = Leb(bytes[..(obu.Payload + obu.PayloadLength)], ref index);
            return bytes.Slice(index, obu.MetadataType == 1 ? 4 : 24).ToArray();
        }
        private static void ValidateTrailing(ReadOnlySpan<byte> bytes, int at, int fields)
        {
            if (bytes.Length - at < fields + 1 || bytes[at + fields] != 0x80 || bytes[(at + fields + 1)..].ContainsAnyExcept((byte)0))
            {
                throw new InvalidDataException("Invalid AV1 metadata trailing bits.");
            }
        }
        internal sealed record Obu(int Start, int Length, int Type, ulong MetadataType, int Payload, int PayloadLength);
        internal static List<Obu> Read(ReadOnlySpan<byte> bytes, bool allowFinalWithoutSize = false)
        {
            var result = new List<Obu>();
            int at = 0;
            while (at < bytes.Length)
            {
                int start = at;
                byte header = bytes[at++];
                int type = (header >> 3) & 15;
                if ((header & 0x81) != 0 || !allowFinalWithoutSize && (header & 2) == 0 || type == 0 || type is >= 9 and <= 14)
                {
                    throw new InvalidDataException("Invalid AV1 OBU header.");
                }

                if ((header & 4) != 0)
                {
                    if (at >= bytes.Length || (bytes[at++] & 7) != 0)
                    {
                        throw new InvalidDataException("Invalid AV1 OBU extension.");
                    }
                }
                int size = (header & 2) != 0 ? checked((int)Leb(bytes, ref at)) : bytes.Length - at;
                if (size > bytes.Length - at)
                {
                    throw new InvalidDataException("Truncated AV1 OBU.");
                }

                ulong metadataType = 0;
                if (type == 5)
                {
                    int index = at;
                    metadataType = Leb(bytes[..(at + size)], ref index);
                    if (metadataType is 1 or 2)
                    {
                        if ((header & 4) != 0)
                        {
                            throw new InvalidDataException("Layer-specific static AV1 metadata is forbidden.");
                        }

                        ValidateTrailing(bytes[..(at + size)], index, metadataType == 1 ? 4 : 24);
                    }
                }
                int payload = at;
                at += size;
                result.Add(new(start, at - start, type, metadataType, payload, size));
            }
            return result;
        }
        private static ulong Leb(ReadOnlySpan<byte> bytes, ref int at)
        {
            ulong value = 0;
            for (int n = 0; n < 8; n++)
            {
                if (at >= bytes.Length)
                {
                    throw new InvalidDataException("Truncated AV1 leb128.");
                }

                byte b = bytes[at++];
                value |= (ulong)(b & 127) << (n * 7);
                if ((b & 128) == 0)
                {
                    if (value > uint.MaxValue)
                    {
                        throw new InvalidDataException("Oversized AV1 leb128.");
                    }

                    return value;
                }
            }
            throw new InvalidDataException("Invalid AV1 leb128.");
        }
    }
}
