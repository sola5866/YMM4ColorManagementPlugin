using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic
{
    internal sealed record ImageStorageMetadata(string Container, bool EmbeddedIcc, bool DeclaredSrgb, bool OtherColor, bool TransparencyDeclared = false);

    // WIC がメタデータを落とす前に、元のコンテナーから色の宣言を読み取る。
    // サポート外の宣言がある場合は取得を拒否し、ICC なしとして扱わない。
    internal static class ImageStorageMetadataReader
    {
        internal static ImageStorageMetadata Read(byte[] bytes)
        {
            var data = bytes.AsSpan();
            if (data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            {
                return Png(data);
            }

            if (data.Length >= 4 && data[0] == 255 && data[1] == 216)
            {
                return Jpeg(data);
            }

            if (data.Length >= 8 && (data[..4].SequenceEqual(new byte[] { 73, 73, 42, 0 })
                || data[..4].SequenceEqual(new byte[] { 77, 77, 0, 42 })))
            {
                return Tiff(data);
            }

            if (data.Length >= 54 && data[0] == 66 && data[1] == 77)
            {
                return Bmp(data);
            }

            throw new NotSupportedException("image-container-not-supported");
        }

        private static ImageStorageMetadata Png(ReadOnlySpan<byte> data)
        {
            var icc = false;
            var srgb = false;
            var other = false;
            var ended = false;
            var transparency = false;
            for (var offset = 8; offset < data.Length;)
            {
                if (data.Length - offset < 12)
                {
                    throw new InvalidDataException("png-chunk-truncated");
                }

                var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4)));
                if (length > data.Length - offset - 12)
                {
                    throw new InvalidDataException("png-chunk-size-invalid");
                }

                var name = Encoding.ASCII.GetString(data.Slice(offset + 4, 4));
                var payload = data.Slice(offset + 8, length);
                switch (name)
                {
                    case "iCCP":
                        if (icc)
                        {
                            throw new InvalidDataException("multiple-png-icc");
                        }

                        icc = true;
                        break;
                    case "sRGB":
                        if (srgb || length != 1 || payload[0] > 3)
                        {
                            throw new InvalidDataException("png-srgb-invalid");
                        }

                        srgb = true;
                        break;
                    case "gAMA":
                    case "cHRM":
                        other = true;
                        break;
                    case "cICP":
                    case "mDCV":
                    case "cLLI":
                    case "gmAP":
                    case "acTL":
                        throw new NotSupportedException("png-hdr-or-animation-declaration");
                    case "zTXt":
                        throw new NotSupportedException("compressed-png-text-not-inspected");
                    case "iTXt":
                        var keywordEnd = payload.IndexOf((byte)0);
                        if (keywordEnd < 1 || keywordEnd + 3 > payload.Length || payload[keywordEnd + 1] != 0)
                        {
                            throw new NotSupportedException("compressed-or-invalid-png-itxt");
                        }

                        RejectHdrText(payload);
                        break;
                    case "tEXt":
                        RejectHdrText(payload);
                        break;
                    case "eXIf":
                        var exif = Tiff(payload, exifOnly: true);
                        srgb |= exif.DeclaredSrgb;
                        other |= exif.OtherColor;
                        break;
                    case "tRNS":
                        transparency = true;
                        break;
                    case "IHDR":
                    case "PLTE":
                    case "IDAT":
                    case "bKGD":
                    case "pHYs":
                    case "tIME":
                    case "sBIT":
                    case "hIST":
                        break;
                    case "IEND":
                        ended = true;
                        break;
                    default:
                        throw new NotSupportedException("png-chunk-not-inspected:" + name);
                }
                offset = checked(offset + length + 12);
                if (ended)
                {
                    if (offset != data.Length)
                    {
                        throw new NotSupportedException("png-trailing-data");
                    }

                    break;
                }
            }
            if (!ended || icc && srgb)
            {
                throw new InvalidDataException("png-color-or-end-invalid");
            }

            return new("PNG", icc, srgb, other && !srgb, transparency);
        }

        private static ImageStorageMetadata Jpeg(ReadOnlySpan<byte> data)
        {
            var icc = false;
            var srgb = false;
            var other = false;
            var scanned = false;
            for (var offset = 2; offset < data.Length;)
            {
                if (data[offset++] != 255)
                {
                    throw new InvalidDataException("jpeg-marker-invalid");
                }

                while (offset < data.Length && data[offset] == 255)
                {
                    offset++;
                }

                if (offset >= data.Length)
                {
                    throw new InvalidDataException("jpeg-marker-truncated");
                }

                var marker = data[offset++];
                if (marker == 217)
                {
                    if (!scanned)
                    {
                        throw new InvalidDataException("jpeg-image-data-missing");
                    }

                    if (offset != data.Length)
                    {
                        throw new NotSupportedException("jpeg-trailing-data");
                    }

                    return new("JPEG", icc, srgb, other);
                }
                if (marker is 0 or 216)
                {
                    throw new InvalidDataException("jpeg-unexpected-marker");
                }

                if (marker is >= 208 and <= 215 or 1)
                {
                    continue;
                }

                if (data.Length - offset < 2)
                {
                    throw new InvalidDataException("jpeg-segment-truncated");
                }

                var length = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
                if (length < 2 || length > data.Length - offset)
                {
                    throw new InvalidDataException("jpeg-segment-size-invalid");
                }

                var payload = data.Slice(offset + 2, length - 2);
                if (marker == 235 || marker == 226 && payload.StartsWith("MPF\0"u8))
                {
                    throw new NotSupportedException("jpeg-hdr-or-multiple-picture");
                }

                if (marker == 226 && payload.StartsWith("ICC_PROFILE\0"u8))
                {
                    icc = true;
                }

                if (marker == 225 && payload.StartsWith("Exif\0\0"u8))
                {
                    var exif = Tiff(payload[6..], exifOnly: true);
                    srgb |= exif.DeclaredSrgb;
                    other |= exif.OtherColor;
                }
                if (marker is >= 224 and <= 239)
                {
                    RejectHdrText(payload);
                }

                offset += length;
                if (marker == 218)
                {
                    scanned = true;
                    // FF00 のバイトスタッフィングと再開マーカーはエントロピー符号化データに属する。
                    // それ以外は後続スキャンのマーカーも含めてメタデータの解析へ戻す。
                    while (offset < data.Length)
                    {
                        if (data[offset] != 255)
                        {
                            offset++;
                            continue;
                        }
                        var start = offset++;
                        while (offset < data.Length && data[offset] == 255)
                        {
                            offset++;
                        }

                        if (offset >= data.Length)
                        {
                            throw new InvalidDataException("jpeg-entropy-truncated");
                        }

                        if (data[offset] == 0 || data[offset] is >= 208 and <= 215)
                        {
                            offset++;
                            continue;
                        }
                        offset = start;
                        break;
                    }
                }
            }
            throw new InvalidDataException("jpeg-image-data-missing");
        }

        private static ImageStorageMetadata Tiff(ReadOnlySpan<byte> data, bool exifOnly = false)
        {
            if (data.Length < 8)
            {
                throw new InvalidDataException("tiff-header-truncated");
            }

            var little = data[0] == 73 && data[1] == 73;
            if (!little && !(data[0] == 77 && data[1] == 77))
            {
                throw new InvalidDataException("tiff-byte-order-invalid");
            }

            ushort U16(ReadOnlySpan<byte> value) => little ? BinaryPrimitives.ReadUInt16LittleEndian(value) : BinaryPrimitives.ReadUInt16BigEndian(value);
            uint U32(ReadOnlySpan<byte> value) => little ? BinaryPrimitives.ReadUInt32LittleEndian(value) : BinaryPrimitives.ReadUInt32BigEndian(value);
            if (U16(data[2..]) != 42)
            {
                throw new NotSupportedException("tiff-variant-unsupported");
            }

            var icc = false;
            var srgb = false;
            var other = false;
            var queue = new Queue<int>();
            queue.Enqueue(checked((int)U32(data[4..])));
            var seen = new HashSet<int>();
            while (queue.Count != 0)
            {
                var offset = queue.Dequeue();
                if (!seen.Add(offset) || seen.Count > 2 || offset < 8 || offset > data.Length - 2)
                {
                    throw new InvalidDataException("tiff-ifd-invalid");
                }

                var count = U16(data[offset..]);
                if (count > 4096 || data.Length - offset - 2 < count * 12 + 4)
                {
                    throw new InvalidDataException("tiff-ifd-truncated");
                }

                for (var index = 0; index < count; index++)
                {
                    var entry = data.Slice(offset + 2 + index * 12, 12);
                    var tag = U16(entry);
                    var type = U16(entry[2..]);
                    var n = U32(entry[4..]);
                    if (tag is not (258 or 262 or 301 or 318 or 319 or 332 or 334 or 339 or 700 or 34665 or 34675 or 40961))
                    {
                        continue;
                    }

                    var size = type switch
                    {
                        1 or 2 or 7 => 1,
                        3 => 2,
                        4 or 9 or 13 => 4,
                        5 or 10 => 8,
                        _ => throw new NotSupportedException("tiff-color-tag-type")
                    };
                    var length = checked((int)n * size);
                    var start = length <= 4 ? offset + 2 + index * 12 + 8 : checked((int)U32(entry[8..]));
                    if (length < 1 || start < 0 || start > data.Length - length)
                    {
                        throw new InvalidDataException("tiff-color-tag-truncated");
                    }

                    var value = data.Slice(start, length);
                    switch (tag)
                    {
                        case 34675:
                            icc = true;
                            break;
                        case 34665:
                            if (length != 4)
                            {
                                throw new InvalidDataException("tiff-exif-pointer");
                            }

                            queue.Enqueue(checked((int)U32(value)));
                            break;
                        case 40961:
                            if (type != 3 || length != 2)
                            {
                                throw new InvalidDataException("tiff-exif-color-space");
                            }

                            if (U16(value) == 1)
                            {
                                srgb = true;
                            }
                            else
                            {
                                other = true;
                            }

                            break;
                        case 258:
                            if (!exifOnly)
                            {
                                for (var p = 0; p < length; p += 2)
                                {
                                    if (type != 3 || length % 2 != 0 || U16(value[p..]) > 16)
                                    {
                                        throw new NotSupportedException("tiff-depth-unsupported");
                                    }
                                }
                            }

                            break;
                        case 339:
                            for (var p = 0; p < length; p += 2)
                            {
                                if (type != 3 || length % 2 != 0 || U16(value[p..]) != 1)
                                {
                                    throw new NotSupportedException("tiff-float-or-signed-input");
                                }
                            }

                            break;
                        case 262:
                            if (!exifOnly && (type != 3 || U16(value) is not (0 or 1 or 2 or 3 or 5 or 6)))
                            {
                                throw new NotSupportedException("tiff-color-model-unsupported");
                            }

                            break;
                        case 332:
                            if (type != 3 || length != 2 || U16(value) != 1)
                            {
                                throw new NotSupportedException("tiff-non-cmyk-ink-set");
                            }

                            break;
                        case 334:
                            if (type != 3 || length != 2 || U16(value) != 4)
                            {
                                throw new NotSupportedException("tiff-non-cmyk-ink-count");
                            }

                            break;
                        case 700:
                            RejectHdrText(value);
                            break;
                        default:
                            other = true;
                            break;
                    }
                }
            }
            return new("TIFF", icc, srgb, other);
        }

        private static ImageStorageMetadata Bmp(ReadOnlySpan<byte> data)
        {
            var header = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14, 4)));
            if (header is not (40 or 52 or 56 or 108 or 124) || header > data.Length - 14)
            {
                throw new NotSupportedException("bmp-header-unsupported");
            }

            if (header < 108)
            {
                return new("BMP", false, false, false);
            }

            var color = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(14 + 56, 4));
            return color switch
            {
                0x73524742 => new("BMP", false, true, false),
                0x4D424544 when header >= 124 => new("BMP", true, false, false),
                _ => throw new NotSupportedException("bmp-color-declaration-unsupported"),
            };
        }

        private static void RejectHdrText(ReadOnlySpan<byte> data)
        {
            var text = Encoding.UTF8.GetString(data);
            if (text.Contains("hdrgm", StringComparison.OrdinalIgnoreCase)
                || text.Contains("GainMap", StringComparison.OrdinalIgnoreCase)
                || text.Contains("hdr-gain-map", StringComparison.OrdinalIgnoreCase)
                || text.Contains("HDRHeadroom", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException("hdr-metadata-declared");
            }
        }
    }
}
