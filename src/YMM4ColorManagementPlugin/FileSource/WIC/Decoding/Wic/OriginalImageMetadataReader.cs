using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Wic
{
    // 元のコンテナーが持つ ICC の位置だけを調べる。展開とコピーは予約を得た後に行う。
    internal static class OriginalImageMetadataReader
    {
        private const int MaxProfileBytes = 16 * 1024 * 1024;

        private enum Container { Unknown, Png, Jpeg, Tiff, Bmp }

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
                return Identify(header[..read]) != Container.Unknown;
            }
            catch (Exception error) when (WicImageReadFailure.IsUnavailableFile(error))
            {
                return false;
            }
        }

        private static Container Identify(ReadOnlySpan<byte> data)
        {
            ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (data.StartsWith(pngSignature))
            {
                return Container.Png;
            }
            if (data.Length >= 4 && data[0] == 255 && data[1] == 216)
            {
                return Container.Jpeg;
            }
            if (data.Length >= 8 && (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)))
            {
                return Container.Tiff;
            }
            return data.Length >= 54 && data.StartsWith("BM"u8) ? Container.Bmp : Container.Unknown;
        }

        internal static Result Read(ReadOnlySpan<byte> data)
            => Identify(data) switch
            {
                Container.Png => ReadPng(data),
                Container.Jpeg => ReadJpeg(data),
                Container.Tiff => ReadTiff(data),
                Container.Bmp => ReadBmp(data),
                _ => throw new WicImageReadFailure.Declined("image-container-not-supported"),
            };

        internal readonly record struct ProfileRange(int Offset, int Length);

        internal sealed record Result(int OriginalIndexDepth = 0, bool OriginalGray = false)
        {
            internal ProfileRange Profile { get; init; }
            internal ProfileRange[]? ProfileParts { get; init; }
            internal bool Compressed { get; init; }
            internal string? ProfileFailure { get; init; }
            internal bool HasProfile => Profile.Length > 0 || ProfileParts is not null;

            internal void RequireProfileLocation()
            {
                if (ProfileFailure is { } failure)
                {
                    throw new WicImageReadFailure.StandardDecoderRequired(failure);
                }
            }

            internal byte[] ReadProfile(byte[] bytes)
            {
                RequireProfileLocation();
                if (ProfileParts is { } parts)
                {
                    var profile = new byte[parts.Sum(part => part.Length)];
                    var offset = 0;
                    foreach (var part in parts)
                    {
                        bytes.AsSpan(part.Offset, part.Length).CopyTo(profile.AsSpan(offset));
                        offset += part.Length;
                    }
                    return profile;
                }

                return Compressed
                    ? InflatePngProfile(bytes, Profile)
                    : bytes.AsSpan(Profile.Offset, Profile.Length).ToArray();
            }
        }

        private static Result ReadPng(ReadOnlySpan<byte> data)
        {
            if (data.Length < 33 || Big32(data[8..]) != 13 || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
            {
                throw new InvalidDataException("png-header-invalid");
            }

            var color = data[25];
            var result = new Result(color == 3 ? data[24] : 0, color is 0 or 4);
            var seenProfile = false;
            var animated = false;
            var seenData = false;
            for (var offset = 33; offset < data.Length;)
            {
                if (data.Length - offset < 12)
                {
                    throw new InvalidDataException("png-chunk-truncated");
                }

                var size = Big32(data[offset..]);
                if (size > data.Length - offset - 12)
                {
                    throw new InvalidDataException("png-chunk-size-invalid");
                }

                var length = (int)size;
                var name = data.Slice(offset + 4, 4);
                var payload = data.Slice(offset + 8, length);
                if (name.SequenceEqual("iCCP"u8))
                {
                    var keyLength = payload.IndexOf((byte)0);
                    if (seenProfile)
                    {
                        result = result with { ProfileFailure = "multiple-png-icc" };
                    }
                    else if (keyLength is < 1 or > 79 || keyLength + 2 >= length || payload[keyLength + 1] != 0)
                    {
                        result = result with { ProfileFailure = "png-icc-header" };
                    }
                    else
                    {
                        result = result with
                        {
                            Compressed = true,
                            Profile = new(offset + 8 + keyLength + 2, length - keyLength - 2)
                        };
                    }

                    seenProfile = true;
                }
                else if (name.SequenceEqual("acTL"u8))
                {
                    animated = true;
                }
                else if (name.SequenceEqual("IDAT"u8))
                {
                    seenData = true;
                }

                offset += length + 12;
                if (name.SequenceEqual("IEND"u8))
                {
                    if (offset != data.Length || length != 0 || !seenData)
                    {
                        throw new InvalidDataException("png-end-invalid");
                    }

                    if (animated)
                    {
                        throw new WicImageReadFailure.StandardDecoderRequired("multiple-image-frames");
                    }

                    return result;
                }
            }

            throw new InvalidDataException("png-end-missing");
        }

        private static byte[] InflatePngProfile(byte[] bytes, ProfileRange profile)
        {
            try
            {
                using var input = new MemoryStream(bytes, profile.Offset, profile.Length, writable: false);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                Span<byte> size = stackalloc byte[4];
                zlib.ReadExactly(size);
                var length = Big32(size);
                if (length is < 132 or > MaxProfileBytes)
                {
                    throw new InvalidDataException("image-icc-size");
                }

                var expanded = new byte[(int)length];
                size.CopyTo(expanded);
                zlib.ReadExactly(expanded.AsSpan(size.Length));
                if (zlib.ReadByte() != -1 || profile.Length < 6 ||
                    Big32(bytes.AsSpan(profile.Offset + profile.Length - 4)) != Adler32(expanded))
                {
                    throw new InvalidDataException("png-icc-stream-size-or-checksum");
                }

                return expanded;
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
            {
                throw new WicImageReadFailure.StandardDecoderRequired("png-icc-decompression-failed", error);
            }
        }

        private static uint Adler32(ReadOnlySpan<byte> bytes)
        {
            const uint modulus = 65521;
            uint a = 1, b = 0;
            while (!bytes.IsEmpty)
            {
                // 5,552 バイトずつ剰余を取り、加算値を uint の範囲に収める。
                var count = Math.Min(bytes.Length, 5552);
                foreach (var value in bytes[..count])
                {
                    a += value;
                    b += a;
                }

                a %= modulus;
                b %= modulus;
                bytes = bytes[count..];
            }

            return (b << 16) | a;
        }

        private static Result ReadJpeg(ReadOnlySpan<byte> data)
        {
            ProfileRange[]? parts = null;
            var total = 0;
            var scanned = false;
            var multiplePictures = false;
            string? failure = null;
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
                if (marker == 217 && scanned)
                {
                    if (multiplePictures)
                    {
                        throw new WicImageReadFailure.StandardDecoderRequired("multiple-image-frames");
                    }

                    if (parts?.Any(part => part.Length == 0) == true)
                    {
                        failure ??= "jpeg-icc-incomplete";
                    }

                    return new Result { ProfileParts = parts, ProfileFailure = failure };
                }
                if (marker is 0 or 216 or 217)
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

                var length = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
                if (length < 2 || length > data.Length - offset)
                {
                    throw new InvalidDataException("jpeg-segment-size-invalid");
                }

                var payload = data.Slice(offset + 2, length - 2);
                if (marker == 226 && payload.StartsWith("ICC_PROFILE\0"u8))
                {
                    if (payload.Length < 15 || payload[12] == 0 || payload[12] > payload[13])
                    {
                        failure ??= "jpeg-icc-sequence";
                    }
                    else
                    {
                        parts ??= new ProfileRange[payload[13]];
                        var index = payload[12] - 1;
                        if (parts.Length != payload[13] || parts[index].Length != 0)
                        {
                            failure ??= "jpeg-icc-sequence";
                        }
                        else
                        {
                            total += payload.Length - 14;
                            if (total > MaxProfileBytes)
                            {
                                failure ??= "image-icc-size";
                            }

                            parts[index] = new(offset + 16, payload.Length - 14);
                        }
                    }
                }
                else if (marker == 226 && payload.StartsWith("MPF\0"u8))
                {
                    multiplePictures = true;
                }

                offset += length;
                if (marker == 218)
                {
                    scanned = true;
                    offset = FindJpegNextMarker(data, offset);
                }
            }

            throw new InvalidDataException("jpeg-image-end-missing");
        }

        private static int FindJpegNextMarker(ReadOnlySpan<byte> data, int offset)
        {
            // スタッフィングと再開マーカーはスキャンのデータに含まれる。
            while (offset < data.Length)
            {
                var start = offset;
                if (data[offset++] != 255)
                {
                    continue;
                }

                while (offset < data.Length && data[offset] == 255)
                {
                    offset++;
                }
                if (offset == data.Length)
                {
                    break;
                }
                if (data[offset] != 0 && data[offset] is not (>= 208 and <= 215))
                {
                    return start;
                }

                offset++;
            }

            throw new InvalidDataException("jpeg-entropy-truncated");
        }

        private static Result ReadTiff(ReadOnlySpan<byte> data)
        {
            var little = data[0] == 73;
            ushort U16(ReadOnlySpan<byte> v) => little ? BinaryPrimitives.ReadUInt16LittleEndian(v) : BinaryPrimitives.ReadUInt16BigEndian(v);
            uint U32(ReadOnlySpan<byte> v) => little ? BinaryPrimitives.ReadUInt32LittleEndian(v) : Big32(v);

            var ifd = U32(data[4..]);
            if (ifd < 8 || ifd > data.Length - 2)
            {
                throw new InvalidDataException("tiff-ifd-invalid");
            }

            var count = U16(data[(int)ifd..]);
            var entriesStart = (int)ifd + 2;
            var entriesSize = count * 12;
            if (count > 4096 || data.Length - entriesStart < entriesSize + 4)
            {
                throw new InvalidDataException("tiff-ifd-truncated");
            }

            ushort photometric = ushort.MaxValue, bitDepth = 0;
            var result = new Result();
            var seen = new HashSet<ushort>();
            string? unsupported = null;
            for (var i = 0; i < count; i++)
            {
                var entryOffset = entriesStart + i * 12;
                var entry = data.Slice(entryOffset, 12);
                var tag = U16(entry);
                if (tag is not (258 or 262 or 332 or 334 or 339 or 34675))
                {
                    continue;
                }

                var type = U16(entry[2..]);
                var values = U32(entry[4..]);
                var newTag = seen.Add(tag);
                if (tag == 34675)
                {
                    var start = values <= 4 ? (uint)(entryOffset + 8) : U32(entry[8..]);
                    if (!newTag || type != 7 || values is < 1 or > MaxProfileBytes ||
                        start > data.Length || values > data.Length - start)
                    {
                        result = result with { ProfileFailure = "tiff-icc-tag-invalid" };
                    }
                    else
                    {
                        result = result with { Profile = new((int)start, (int)values) };
                    }

                    continue;
                }
                if (!newTag || values == 0 || tag is (262 or 332 or 334) && values != 1)
                {
                    throw new InvalidDataException("tiff-image-tag-count");
                }
                if (type != 3)
                {
                    unsupported ??= "tiff-color-tag-type";
                    continue;
                }

                var bytes = (long)values * sizeof(ushort);
                var startValue = bytes <= 4 ? (uint)(entryOffset + 8) : U32(entry[8..]);
                if (startValue > data.Length || bytes > data.Length - startValue)
                {
                    throw new InvalidDataException("tiff-image-tag-truncated");
                }

                var value = data.Slice((int)startValue, (int)bytes);
                var first = U16(value);
                switch (tag)
                {
                    case 258:
                        bitDepth = first;
                        for (var p = 0; p < value.Length; p += 2)
                        {
                            if (U16(value[p..]) is 0 or > 16)
                            {
                                unsupported ??= "tiff-depth-unsupported";
                            }
                        }
                        break;
                    case 262:
                        photometric = first;
                        if (photometric is not (0 or 1 or 2 or 3 or 5 or 6))
                        {
                            unsupported ??= "tiff-color-model-unsupported";
                        }
                        break;
                    case 332 when first != 1:
                        unsupported ??= "tiff-non-cmyk-ink-set";
                        break;
                    case 334 when first != 4:
                        unsupported ??= "tiff-non-cmyk-ink-count";
                        break;
                    case 339:
                        for (var p = 0; p < value.Length; p += 2)
                        {
                            if (U16(value[p..]) != 1)
                            {
                                unsupported ??= "tiff-float-or-signed-input";
                            }
                        }
                        break;
                }
            }

            var next = U32(data[(entriesStart + entriesSize)..]);
            if (next != 0 && (next < 8 || next == ifd || next > data.Length - 2))
            {
                throw new InvalidDataException("tiff-next-ifd-invalid");
            }
            if (unsupported is { } reason)
            {
                throw new WicImageReadFailure.StandardDecoderRequired(reason);
            }

            return result with { OriginalIndexDepth = photometric == 3 ? bitDepth : 0, OriginalGray = photometric is 0 or 1 };
        }

        private static Result ReadBmp(ReadOnlySpan<byte> data)
        {
            var header = BinaryPrimitives.ReadUInt32LittleEndian(data[14..]);
            if (header > data.Length - 14)
            {
                throw new InvalidDataException("bmp-header-truncated");
            }
            if (header is not (40 or 52 or 56 or 108 or 124))
            {
                throw new WicImageReadFailure.StandardDecoderRequired("bmp-header-unsupported");
            }

            var pixels = BinaryPrimitives.ReadUInt32LittleEndian(data[10..]);
            if (pixels < 14 + header || pixels >= data.Length)
            {
                throw new InvalidDataException("bmp-pixel-offset-invalid");
            }

            var depth = BinaryPrimitives.ReadUInt16LittleEndian(data[28..]);
            var result = new Result(depth <= 8 ? depth : 0);
            if (header < 108)
            {
                return result;
            }

            var color = BinaryPrimitives.ReadUInt32LittleEndian(data[70..]);
            if (color == 0x4C494E4B)
            {
                // リンク先が WIC に渡らないよう、デコーダーを生成する前に拒否する。
                throw new NotSupportedException("external-image-icc-unsupported");
            }
            if (color != 0x4D424544)
            {
                return result;
            }
            if (header != 124)
            {
                return result with { ProfileFailure = "bmp-profile-header" };
            }

            var start = BinaryPrimitives.ReadUInt32LittleEndian(data[126..]);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[130..]);
            if (start < 124 || start > data.Length - 14 || length is < 1 or > MaxProfileBytes ||
                length > data.Length - 14 - start)
            {
                return result with { ProfileFailure = "bmp-profile-bounds" };
            }

            return result with { Profile = new((int)start + 14, (int)length) };
        }

        private static uint Big32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);
    }
}
