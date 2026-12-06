using System.Buffers.Binary;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Metadata.Hdr
{
    /// <summary>この書き出し処理が生成した映像のみの中間 MP4 に、HDR メタデータのボックスを追加します。
    /// 末尾の moov のサイズが変わるため、先行するメディアのオフセットは維持されます。ユーザーのファイルは対象外です。</summary>
    internal static class IntermediateMp4HdrMetadataPatcher
    {
        internal static void Apply(string ownedIntermediate, HdrMetadata metadata, bool includeDecoderMetadata = false)
        {
            if (!metadata.IsSet)
            {
                return;
            }

            metadata.Validate(true);
            var additions = Mp4HdrMetadataWriter.Write(metadata);
            using var file = new FileStream(ownedIntermediate, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            long moovAt = -1;
            int moovSize = 0;
            bool mediaSeen = false;
            Span<byte> header = stackalloc byte[16];
            for (long at = 0; at < file.Length;)
            {
                file.Position = at;
                file.ReadExactly(header[..8]);
                long size = BinaryPrimitives.ReadUInt32BigEndian(header);
                var type = System.Text.Encoding.ASCII.GetString(header.Slice(4, 4));
                int headerSize = 8;
                if (size == 1)
                {
                    file.ReadExactly(header[8..]);
                    size = checked((long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]));
                    headerSize = 16;
                }
                if (size < headerSize || size > file.Length - at)
                {
                    throw new InvalidDataException("Invalid intermediate MP4 box.");
                }

                if (type == "mdat")
                {
                    mediaSeen = true;
                }

                if (type == "moof")
                {
                    throw new InvalidDataException("Fragmented intermediate MP4 is unsupported.");
                }

                if (type == "moov")
                {
                    if (moovAt >= 0 || headerSize != 8 || !mediaSeen || at + size != file.Length || size > 64 * 1024 * 1024)
                    {
                        throw new InvalidDataException("Expected one bounded tail moov after video media.");
                    }

                    moovAt = at;
                    moovSize = checked((int)size);
                }
                at += size;
            }
            if (moovAt < 0)
            {
                throw new InvalidDataException("Intermediate MP4 has no moov.");
            }

            var moov = new byte[moovSize];
            file.Position = moovAt;
            file.ReadExactly(moov);
            var parents = new List<int>();
            int insert = -1;
            int samples = 0;
            int decoderAt = -1;
            Walk(moov, 0, moov.Length, [], parents, ref insert, ref samples, ref decoderAt);
            if (samples != 1 || insert < 0)
            {
                throw new InvalidDataException("Expected one HEVC video sample entry.");
            }

            using var assembled = new MemoryStream();
            int delta = additions.Length;
            if (includeDecoderMetadata)
            {
                if (decoderAt < 0)
                {
                    throw new InvalidDataException("HEVC decoder configuration is missing.");
                }

                int oldSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(decoderAt)));
                var decoder = HevcDecoderConfigurationHdrSeiWriter.Append(moov.AsSpan(decoderAt, oldSize), metadata);
                assembled.Write(moov.AsSpan(0, decoderAt));
                assembled.Write(decoder);
                assembled.Write(moov.AsSpan(decoderAt + oldSize, insert - decoderAt - oldSize));
                delta += decoder.Length - oldSize;
            }
            else
            {
                assembled.Write(moov.AsSpan(0, insert));
            }

            assembled.Write(additions);
            assembled.Write(moov.AsSpan(insert));
            var result = assembled.ToArray();
            foreach (int parent in parents)
            {
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(parent), checked(BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(parent)) + (uint)delta));
            }

            file.Position = moovAt;
            file.Write(result);
            file.SetLength(checked(moovAt + result.Length));
            file.Flush(true);
        }
        private static void Walk(byte[] data, int start, int end, List<int> ancestors, List<int> parents, ref int insert, ref int samples, ref int decoderAt)
        {
            for (int at = start; at < end;)
            {
                if (end - at < 8)
                {
                    throw new InvalidDataException("Truncated MP4 metadata box.");
                }

                int size = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)));
                if (size < 8 || size > end - at)
                {
                    throw new InvalidDataException("Invalid MP4 metadata size.");
                }

                string type = System.Text.Encoding.ASCII.GetString(data, at + 4, 4);
                var path = new List<int>(ancestors) { at };
                if (type is "moov" or "trak" or "mdia" or "minf" or "stbl")
                {
                    Walk(data, at + 8, at + size, path, parents, ref insert, ref samples, ref decoderAt);
                }
                else if (type == "stsd")
                {
                    if (size < 16 || BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 12)) != 1)
                    {
                        throw new InvalidDataException("Expected one sample description.");
                    }

                    Walk(data, at + 16, at + size, path, parents, ref insert, ref samples, ref decoderAt);
                }
                else if (type is "hev1" or "hvc1")
                {
                    if (size < 86)
                    {
                        throw new InvalidDataException("Truncated HEVC sample entry.");
                    }

                    for (int child = at + 86; child < at + size;)
                    {
                        if (at + size - child < 8)
                        {
                            throw new InvalidDataException("Truncated sample entry child.");
                        }

                        int childSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(child)));
                        if (childSize < 8 || childSize > at + size - child)
                        {
                            throw new InvalidDataException("Invalid sample entry child.");
                        }

                        string childType = System.Text.Encoding.ASCII.GetString(data, child + 4, 4);
                        if (childType is "mdcv" or "clli")
                        {
                            throw new InvalidDataException("Unexpected existing HDR container metadata; refusing to duplicate or replace it.");
                        }

                        if (childType == "hvcC")
                        {
                            if (decoderAt >= 0)
                            {
                                throw new InvalidDataException("Duplicate HEVC decoder configuration.");
                            }

                            decoderAt = child;
                        }
                        child += childSize;
                    }
                    samples++;
                    insert = at + size;
                    parents.AddRange(path);
                }
                at += size;
            }
        }
    }
}
