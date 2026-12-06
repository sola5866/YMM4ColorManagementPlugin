using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic
{
    // 元のファイルに埋め込まれた ICC を読み取る。WIC が補った色コンテキストは使わない。
    internal static class OriginalImageMetadataReader
    {
        // 対象外の候補はカラーマネジメントの受付前に辞退し、後続の PSD や SVG の候補に渡します。
        internal static bool IsSupportedFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                Span<byte> header = stackalloc byte[54];
                var read = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
                return IsSupportedContainer(header[..read]);
            }
            catch (Exception error) when (WicImageReadFailure.IsUnavailableFile(error))
            {
                return false;
            }
        }

        // 入力プラグインの選択だけに使う。取得時にメタデータ、ICC、画素を検証する。
        internal static bool IsSupportedContainer(ReadOnlySpan<byte> data)
            => data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || data.Length >= 4 && data[0] == 255 && data[1] == 216
            || data.Length >= 8 && (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual(new byte[] { 77, 77, 0, 42 }))
            || data.Length >= 54 && data[0] == 66 && data[1] == 77;
        internal sealed record Result(string Container, byte[] Profile, ImageColorDeclarations Declarations, int OriginalIndexDepth = 0, bool OriginalGray = false);
        internal static Result Read(byte[] bytes, bool retrieve = true)
        {
            var data = bytes.AsSpan();
            byte[] profile = [];
            bool present = false, external = false;
            string container;
            var originalIndex = 0;
            var originalGray = false;
            try
            {
                if (data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                {
                    container = "PNG";
                    var ended = false;
                    if (data.Length < 33)
                    {
                        throw new InvalidDataException("png-header-truncated");
                    }

                    originalIndex = data[25] == 3 ? data[24] : 0;
                    originalGray = data[25] is 0 or 4;
                    for (var offset = 8; offset < data.Length;)
                    {
                        if (data.Length - offset < 12)
                        {
                            throw new InvalidDataException("png-chunk-truncated");
                        }

                        var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data[offset..]));
                        if (length > data.Length - offset - 12)
                        {
                            throw new InvalidDataException("png-chunk-size-invalid");
                        }

                        var name = data.Slice(offset + 4, 4);
                        var value = data.Slice(offset + 8, length);
                        if (name.SequenceEqual("iCCP"u8))
                        {
                            if (present)
                            {
                                throw new InvalidDataException("multiple-png-icc");
                            }

                            present = true;
                            var end = value.IndexOf((byte)0);
                            if (end < 1 || end > 79 || end + 2 > value.Length || value[end + 1] != 0)
                            {
                                throw new InvalidDataException("png-icc-header");
                            }

                            if (!retrieve)
                            {
                                offset = checked(offset + length + 12);
                                continue;
                            }
                            using var input = new MemoryStream(bytes, offset + 8 + end + 2, length - end - 2, false);
                            using var z = new ZLibStream(input, CompressionMode.Decompress);
                            using var output = new MemoryStream();
                            var buffer = new byte[8192];
                            int read;
                            while ((read = z.Read(buffer)) > 0)
                            {
                                if (output.Length + read > 16 * 1024 * 1024)
                                {
                                    throw new InvalidDataException("image-icc-size");
                                }

                                output.Write(buffer, 0, read);
                            }
                            profile = output.ToArray();
                        }
                        if (name.SequenceEqual("acTL"u8))
                        {
                            throw WicImageReadFailure.UseStandardWic(new NotSupportedException("multiple-image-frames"));
                        }

                        offset = checked(offset + length + 12);
                        if (name.SequenceEqual("IEND"u8))
                        {
                            ended = true;
                            if (offset != data.Length)
                            {
                                throw new InvalidDataException("png-trailing-data");
                            }

                            break;
                        }
                    }
                    if (!ended)
                    {
                        throw new InvalidDataException("png-end-missing");
                    }
                }
                else if (data.Length >= 4 && data[0] == 255 && data[1] == 216)
                {
                    container = "JPEG";
                    var parts = new SortedDictionary<int, byte[]>();
                    int total = 0;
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
                            break;
                        }

                        if (marker is >= 208 and <= 215 or 1)
                        {
                            continue;
                        }

                        if (data.Length - offset < 2)
                        {
                            throw new InvalidDataException("jpeg-segment-truncated");
                        }

                        var length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
                        if (length < 2 || length > data.Length - offset)
                        {
                            throw new InvalidDataException("jpeg-segment-size-invalid");
                        }

                        var value = data.Slice(offset + 2, length - 2);
                        if (marker == 226 && value.StartsWith("ICC_PROFILE\0"u8))
                        {
                            present = true;
                            if (value.Length < 14 || value[12] == 0 || value[13] == 0 || value[12] > value[13] || total != 0 && total != value[13] || !parts.TryAdd(value[12], retrieve ? value[14..].ToArray() : []))
                            {
                                throw new InvalidDataException("jpeg-icc-sequence");
                            }

                            total = value[13];
                        }
                        offset += length;
                        if (marker == 218)
                        {
                            while (offset < data.Length)
                            {
                                if (data[offset++] != 255)
                                {
                                    continue;
                                }

                                var start = offset - 1;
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
                    if (present)
                    {
                        if (parts.Count != total)
                        {
                            throw new InvalidDataException("jpeg-icc-incomplete");
                        }

                        if (retrieve)
                        {
                            profile = parts.Values.SelectMany(x => x).ToArray();
                        }
                    }
                }
                else if (data.Length >= 8 && (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual(new byte[] { 77, 77, 0, 42 })))
                {
                    container = "TIFF";
                    var little = data[0] == 73;
                    ushort U16(ReadOnlySpan<byte> v) => little ? BinaryPrimitives.ReadUInt16LittleEndian(v) : BinaryPrimitives.ReadUInt16BigEndian(v);
                    uint U32(ReadOnlySpan<byte> v) => little ? BinaryPrimitives.ReadUInt32LittleEndian(v) : BinaryPrimitives.ReadUInt32BigEndian(v);
                    var offset = checked((int)U32(data[4..]));
                    if (offset < 8 || offset > data.Length - 2)
                    {
                        throw new InvalidDataException("tiff-ifd-invalid");
                    }

                    var count = U16(data[offset..]);
                    var photo = -1;
                    var bits = 0;
                    if (count > 4096 || data.Length - offset - 2 < count * 12 + 4)
                    {
                        throw new InvalidDataException("tiff-ifd-truncated");
                    }

                    for (var i = 0; i < count; i++)
                    {
                        var entry = data.Slice(offset + 2 + i * 12, 12);
                        var tag = U16(entry);
                        if (tag == 262)
                        {
                            photo = U16(entry[8..]);
                            originalGray = photo is 0 or 1;
                        }
                        if (tag == 258)
                        {
                            var n = U32(entry[4..]);
                            var startBits = n <= 2 ? offset + 2 + i * 12 + 8 : checked((int)U32(entry[8..]));
                            if (n < 1 || startBits < 0 || startBits > data.Length - 2)
                            {
                                throw new InvalidDataException("tiff-sample-depth-bounds");
                            }

                            bits = U16(data[startBits..]);
                        }
                        if (tag != 34675)
                        {
                            continue;
                        }

                        if (present)
                        {
                            throw new InvalidDataException("multiple-tiff-icc");
                        }

                        present = true;
                        var length = checked((int)U32(entry[4..]));
                        var start = length <= 4 ? offset + 2 + i * 12 + 8 : checked((int)U32(entry[8..]));
                        if (U16(entry[2..]) != 7 || length < 1 || length > 16 * 1024 * 1024 || start < 0 || start > data.Length - length)
                        {
                            throw new InvalidDataException("tiff-icc-bounds");
                        }

                        if (retrieve)
                        {
                            profile = data.Slice(start, length).ToArray();
                        }
                    }
                    if (photo == 3)
                    {
                        originalIndex = bits;
                    }
                }
                else if (data.Length >= 54 && data[0] == 66 && data[1] == 77)
                {
                    container = "BMP";
                    var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(data[28..]);
                    originalIndex = bitCount <= 8 ? bitCount : 0;
                    var size = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[14..]));
                    if (size is not (40 or 52 or 56 or 108 or 124) || size > data.Length - 14)
                    {
                        throw new NotSupportedException("bmp-header-unsupported");
                    }

                    if (size >= 108)
                    {
                        var color = BinaryPrimitives.ReadUInt32LittleEndian(data[(14 + 56)..]);
                        external = color == 0x4C494E4B;
                        present = color == 0x4D424544;
                        if (present || external)
                        {
                            if (size != 124)
                            {
                                throw new InvalidDataException("bmp-profile-header");
                            }

                            var start = checked(14 + (int)BinaryPrimitives.ReadUInt32LittleEndian(data[(14 + 112)..]));
                            var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data[(14 + 116)..]));
                            if (start < 14 + 124 || length < 1 || length > 16 * 1024 * 1024 || start > data.Length - length)
                            {
                                throw new InvalidDataException("bmp-profile-bounds");
                            }

                            if (present && retrieve)
                            {
                                profile = data.Slice(start, length).ToArray();
                            }
                        }
                    }
                }
                else
                {
                    throw new NotSupportedException("image-container-not-supported");
                }
            }
            catch (InvalidDataException) when (present) { return Finish(bytes, Container(bytes), [], EmbeddedImageIccState.Failed, external, originalIndex, originalGray); }
            if (retrieve && present && profile.Length == 0)
            {
                return Finish(bytes, container, [], EmbeddedImageIccState.Failed, external, originalIndex, originalGray);
            }

            return Finish(bytes, container, profile, present ? EmbeddedImageIccState.Retrieved : EmbeddedImageIccState.Absent, external, originalIndex, originalGray);
        }
        private static string Container(byte[] b) => b[0] == 137 ? "PNG" : b[0] == 255 ? "JPEG" : b[0] == 66 ? "BMP" : "TIFF";
        private static Result Finish(byte[] bytes, string container, byte[] profile, EmbeddedImageIccState state, bool external, int originalIndex, bool originalGray)
        {
            // TIFF の整数深度、インクの種類と数、コンテナー構造は従来の受け入れ条件で検証する。
            // 他の色宣言で元の ICC を置き換えない。
            try
            {
                _ = ImageStorageMetadataReader.Read(bytes);
            }
            catch (NotSupportedException e) when (e.Message is not ("tiff-non-cmyk-ink-set" or "tiff-non-cmyk-ink-count" or
                "tiff-float-or-signed-input" or "tiff-depth-unsupported" or "tiff-color-model-unsupported" or "tiff-color-tag-type"))
            {
                return new(container, profile, new(state, external), originalIndex, originalGray);
            }
            catch (InvalidDataException e) when (e.Message is "png-srgb-invalid" or "png-color-or-end-invalid")
            {
                return new(container, profile, new(state, external), originalIndex, originalGray);
            }
            return new(container, profile, new(state, external), originalIndex, originalGray);
        }
    }
}
