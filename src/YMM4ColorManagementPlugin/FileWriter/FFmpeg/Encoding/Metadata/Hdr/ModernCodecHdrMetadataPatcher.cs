using System.Buffers.Binary;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Metadata.Hdr
{
    internal sealed record HdrMetadataTransport(bool DecoderMetadata, bool ContainerMetadata);

    /// <summary>この処理が所有する単一トラックで末尾 moov の中間ファイルだけを書き換えます。メディアは順次処理し、メタデータとサンプルのバッファーには上限を設けます。</summary>
    internal static class ModernCodecHdrMetadataPatcher
    {
        private const int Limit = 64 * 1024 * 1024;
        private const int StreamBufferSize = 256 * 1024;
        private sealed class Box(string type, byte[] prefix, List<Box>? children = null)
        {
            internal string Type = type;
            internal byte[] Data = prefix;
            internal readonly List<Box>? Children = children;

            internal byte[] Encode()
            {
                using var stream = new MemoryStream();
                WriteTo(stream);
                return stream.ToArray();
            }

            private void WriteTo(MemoryStream stream)
            {
                int start = checked((int)stream.Position);
                stream.Position += 8;
                stream.Write(Data);
                if (Children is not null)
                {
                    foreach (var child in Children)
                    {
                        child.WriteTo(stream);
                    }
                }

                if (stream.Length > Limit)
                {
                    throw new InvalidDataException("MP4 metadata exceeds its bound.");
                }

                var header = stream.GetBuffer().AsSpan(start, 8);
                BinaryPrimitives.WriteUInt32BigEndian(header, checked((uint)(stream.Position - start)));
                System.Text.Encoding.ASCII.GetBytes(Type, header[4..]);
            }
            internal IEnumerable<Box> Descendants()
            {
                yield return this;
                if (Children is not null)
                {
                    foreach (var child in Children)
                    {
                        foreach (var nested in child.Descendants())
                        {
                            yield return nested;
                        }
                    }
                }
            }
        }
        internal static HdrMetadataTransport Apply(string owned, ResolvedEncodingPlan plan, CancellationToken cancellation)
        {
            var metadata = plan.Configuration.Metadata;
            if (!metadata.IsSet)
            {
                return new(false, false);
            }

            if (plan.CodecName is not "av1" and not "vp9")
            {
                IntermediateMp4HdrMetadataPatcher.Apply(owned, metadata, plan.IsHardware);
                return new(true, true);
            }
            string temporary = owned + ".hdr-" + Guid.NewGuid().ToString("N");
            try
            {
                var access = plan.CodecName == "vp9" ? FileAccess.ReadWrite : FileAccess.Read;
                using (var source = new FileStream(owned, FileMode.Open, access, FileShare.None, StreamBufferSize))
                {
                    long moovAt = -1, mdatStart = -1, mdatEnd = -1;
                    byte[]? moov = null;
                    long prefix = 0;
                    Span<byte> head = stackalloc byte[16];
                    for (long at = 0; at < source.Length;)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        source.Position = at;
                        source.ReadExactly(head[..8]);
                        long size = BinaryPrimitives.ReadUInt32BigEndian(head);
                        string type = System.Text.Encoding.ASCII.GetString(head.Slice(4, 4));
                        int header = 8;
                        if (size == 1)
                        {
                            source.ReadExactly(head[8..]);
                            size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(head[8..]));
                            header = 16;
                        }
                        if (size < header || size > source.Length - at)
                        {
                            throw new InvalidDataException("Invalid owned MP4 top-level box.");
                        }

                        if (type == "mdat")
                        {
                            if (mdatStart >= 0)
                            {
                                throw new InvalidDataException("Multiple intermediate media boxes.");
                            }

                            mdatStart = at + header;
                            mdatEnd = at + size;
                            prefix = at;
                        }
                        else if (type == "moov")
                        {
                            if (moov is not null || header != 8 || mdatStart < 0 || at + size != source.Length || size > Limit)
                            {
                                throw new InvalidDataException("Expected a bounded tail moov.");
                            }

                            moovAt = at;
                            moov = new byte[(int)size];
                            source.Position = at;
                            source.ReadExactly(moov);
                        }
                        else if (type is not "ftyp" and not "free" and not "wide")
                        {
                            throw new InvalidDataException("Unexpected intermediate MP4 structure.");
                        }

                        at = checked(at + size);
                    }
                    if (moov is null || mdatEnd != moovAt)
                    {
                        throw new InvalidDataException("Missing contiguous media/tail metadata.");
                    }

                    var root = Parse(moov, 0, moov.Length).Single();
                    var all = root.Descendants().ToArray();
                    if (all.Count(b => b.Type == "trak") != 1)
                    {
                        throw new InvalidDataException("Expected a video-only intermediate.");
                    }

                    var entry = all.Single(b => b.Type == (plan.CodecName == "av1" ? "av01" : "vp09"));
                    var additions = Mp4HdrMetadataWriter.Write(metadata);
                    foreach (var addition in Parse(additions, 0, additions.Length))
                    {
                        // mdcv と clli は子を持たないので、既存のペイロードをそのまま比較できる。
                        if (entry.Children!.Any(b => b.Type == addition.Type && !b.Data.AsSpan().SequenceEqual(addition.Data)))
                        {
                            throw new InvalidDataException("Conflicting container HDR metadata.");
                        }

                        entry.Children!.RemoveAll(b => b.Type == addition.Type);
                        entry.Children.Add(addition);
                    }
                    if (plan.CodecName == "vp9")
                    {
                        // VP9 はサンプルを変えない。検証済みの末尾 moov だけを所有中の中間ファイルで置換する。
                        var encoded = root.Encode();
                        cancellation.ThrowIfCancellationRequested();
                        source.Position = moovAt;
                        source.Write(encoded);
                        source.SetLength(source.Position);
                        source.Flush(flushToDisk: true);
                        return new(false, true);
                    }
                    else
                    {
                        var av1c = entry.Children!.Single(b => b.Type == "av1C");
                        if (av1c.Data.Length < 4)
                        {
                            throw new InvalidDataException("Truncated av1C.");
                        }

                        av1c.Data = [.. av1c.Data.AsSpan(0, 4), .. Av1MetadataObuWriter.Normalize(av1c.Data.AsSpan(4), metadata)];
                        var stsz = all.Single(b => b.Type == "stsz");
                        var stsc = all.Single(b => b.Type == "stsc");
                        var offsetBox = all.Single(b => b.Type is "stco" or "co64");
                        uint[] sizes = SampleSizes(stsz.Data);
                        long[] offsets = SampleOffsets(stsc.Data, offsetBox, sizes, mdatStart, mdatEnd);
                        uint maximumSize = sizes.Max();
                        if (maximumSize > Limit)
                        {
                            throw new InvalidDataException("AV1 sample exceeds bounded parser size.");
                        }

                        var normalizer = new Av1MetadataObuWriter.Normalizer(metadata);
                        var buffer = new byte[Math.Max((int)maximumSize, StreamBufferSize)];
                        using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamBufferSize);
                        source.Position = 0;
                        Copy(source, output, prefix, buffer, cancellation);
                        long mdatAt = output.Position;
                        output.Write(new byte[16]);
                        for (int i = 0; i < sizes.Length; i++)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (source.Position != offsets[i])
                            {
                                source.Position = offsets[i];
                            }

                            var sample = buffer.AsSpan(0, (int)sizes[i]);
                            source.ReadExactly(sample);
                            // 読み終えたサンプルの位置と長さを、新しいチャンク表の値で置き換える。
                            offsets[i] = output.Position;
                            normalizer.WriteTo(output, sample, allowFinalWithoutSize: true);
                            sizes[i] = checked((uint)(output.Position - offsets[i]));
                        }
                        long tail = output.Position;
                        output.Position = mdatAt;
                        Span<byte> header = stackalloc byte[16];
                        BinaryPrimitives.WriteUInt32BigEndian(header, 1);
                        "mdat"u8.CopyTo(header[4..]);
                        BinaryPrimitives.WriteUInt64BigEndian(header[8..], checked((ulong)(tail - mdatAt)));
                        output.Write(header);
                        output.Position = tail;
                        stsz.Data = new byte[checked(12 + sizes.Length * 4)];
                        BinaryPrimitives.WriteUInt32BigEndian(stsz.Data.AsSpan(8), checked((uint)sizes.Length));
                        for (int i = 0; i < sizes.Length; i++)
                        {
                            BinaryPrimitives.WriteUInt32BigEndian(stsz.Data.AsSpan(12 + i * 4), sizes[i]);
                        }

                        stsc.Data = new byte[20];
                        BinaryPrimitives.WriteUInt32BigEndian(stsc.Data.AsSpan(4), 1);
                        for (int i = 8; i < 20; i += 4)
                        {
                            BinaryPrimitives.WriteUInt32BigEndian(stsc.Data.AsSpan(i), 1);
                        }

                        offsetBox.Type = "co64";
                        offsetBox.Data = new byte[checked(8 + sizes.Length * 8)];
                        BinaryPrimitives.WriteUInt32BigEndian(offsetBox.Data.AsSpan(4), checked((uint)sizes.Length));
                        for (int i = 0; i < sizes.Length; i++)
                        {
                            BinaryPrimitives.WriteUInt64BigEndian(offsetBox.Data.AsSpan(8 + i * 8), checked((ulong)offsets[i]));
                        }

                        output.Write(root.Encode());
                        output.Flush(true);
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                File.Move(temporary, owned, true);
                return new(true, true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
        private static uint[] SampleSizes(byte[] data)
        {
            if (data.Length < 12 || U32(data, 0) != 0)
            {
                throw new InvalidDataException("Invalid stsz.");
            }

            uint fixedSize = U32(data, 4), count = U32(data, 8);
            if (count == 0 || count > Limit / 8 || data.Length != (fixedSize == 0 ? checked(12 + (int)count * 4) : 12))
            {
                throw new InvalidDataException("Invalid sample size count.");
            }

            var result = new uint[(int)count];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = fixedSize == 0 ? U32(data, 12 + i * 4) : fixedSize;
                if (result[i] == 0)
                {
                    throw new InvalidDataException("Empty AV1 sample.");
                }
            }
            return result;
        }
        private static long[] SampleOffsets(byte[] stsc, Box offsets, uint[] sizes, long mediaStart, long mediaEnd)
        {
            if (stsc.Length < 8 || U32(stsc, 0) != 0 || offsets.Data.Length < 8 || U32(offsets.Data, 0) != 0)
            {
                throw new InvalidDataException("Invalid chunk table.");
            }

            int entries = checked((int)U32(stsc, 4)), chunks = checked((int)U32(offsets.Data, 4)), width = offsets.Type == "co64" ? 8 : 4;
            if (entries < 1 || chunks < 1 || stsc.Length != checked(8 + entries * 12) || offsets.Data.Length != checked(8 + chunks * width) || U32(stsc, 8) != 1)
            {
                throw new InvalidDataException("Inconsistent chunk table.");
            }

            for (int i = 0; i < entries; i++)
            {
                if (U32(stsc, 8 + i * 12) == 0 || U32(stsc, 8 + i * 12) > (uint)chunks || i > 0 && U32(stsc, 8 + i * 12) <= U32(stsc, 8 + (i - 1) * 12) || U32(stsc, 12 + i * 12) == 0 || U32(stsc, 16 + i * 12) != 1)
                {
                    throw new InvalidDataException("Invalid chunk mapping.");
                }
            }

            var result = new long[sizes.Length];
            int sample = 0, entry = 0;
            long previousEnd = mediaStart;
            for (int chunk = 1; chunk <= chunks; chunk++)
            {
                if (entry + 1 < entries && U32(stsc, 8 + (entry + 1) * 12) == chunk)
                {
                    entry++;
                }

                long at = width == 8 ? checked((long)BinaryPrimitives.ReadUInt64BigEndian(offsets.Data.AsSpan(8 + (chunk - 1) * 8))) : U32(offsets.Data, 8 + (chunk - 1) * 4);
                if (at < previousEnd)
                {
                    throw new InvalidDataException("Overlapping/out-of-order AV1 chunks.");
                }

                uint count = U32(stsc, 12 + entry * 12);
                if (count > sizes.Length - sample)
                {
                    throw new InvalidDataException("Chunk exceeds sample count.");
                }

                for (int i = 0; i < count; i++)
                {
                    result[sample] = at;
                    at = checked(at + sizes[sample++]);
                    if (at > mediaEnd)
                    {
                        throw new InvalidDataException("Sample exceeds media bounds.");
                    }
                }
                previousEnd = at;
            }
            if (sample != sizes.Length)
            {
                throw new InvalidDataException("Incomplete sample map.");
            }

            return result;
        }
        private static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at, 4));
        private static List<Box> Parse(byte[] data, int start, int end, int depth = 0)
        {
            if (depth > 10)
            {
                throw new InvalidDataException("MP4 nesting limit.");
            }

            var result = new List<Box>();
            for (int at = start; at < end;)
            {
                if (end - at < 8)
                {
                    throw new InvalidDataException("Truncated MP4 box.");
                }

                int size = checked((int)U32(data, at));
                if (size < 8 || size > end - at)
                {
                    throw new InvalidDataException("Invalid MP4 metadata box.");
                }

                string type = System.Text.Encoding.ASCII.GetString(data, at + 4, 4);
                int prefix = type switch
                {
                    "moov" or "trak" or "mdia" or "minf" or "stbl" => 0,
                    "stsd" => 8,
                    "av01" or "vp09" => 78,
                    _ => -1
                };
                if (prefix >= 0)
                {
                    if (size < 8 + prefix || type == "stsd" && U32(data, at + 12) != 1)
                    {
                        throw new InvalidDataException("Invalid MP4 sample description.");
                    }

                    result.Add(new(type, data.AsSpan(at + 8, prefix).ToArray(), Parse(data, at + 8 + prefix, at + size, depth + 1)));
                }
                else
                {
                    result.Add(new(type, data.AsSpan(at + 8, size - 8).ToArray()));
                }

                at += size;
            }
            return result;
        }
        private static void Copy(Stream source, Stream output, long bytes, byte[] buffer, CancellationToken cancellation)
        {
            while (bytes > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                int count = (int)Math.Min(bytes, buffer.Length);
                source.ReadExactly(buffer.AsSpan(0, count));
                output.Write(buffer.AsSpan(0, count));
                bytes -= count;
            }
        }
    }
}
