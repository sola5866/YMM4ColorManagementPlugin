using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>RGB ICC の内容を所有し、同じプロファイルを複数のフレームで共有します。</summary>
    public sealed class IccRgbProfile : IEquatable<IccRgbProfile>
    {
        private readonly byte[] bytes;
        private readonly int hash;
        private readonly bool matrix;

        private IccRgbProfile(byte[] bytes, string? name, bool matrix, bool hasInputTable, bool hasOutputTable)
        {
            this.bytes = bytes;
            this.matrix = matrix;
            DisplayName = name;
            ContentFingerprint = Convert.ToHexString(SHA256.HashData(bytes));
            HasInputTable = hasInputTable;
            HasOutputTable = hasOutputTable;
            hash = StringComparer.Ordinal.GetHashCode(ContentFingerprint);
        }

        public string? DisplayName
        {
            get;
        }
        public byte[] CopyBytes() => (byte[])bytes.Clone();

        // Vortice は CreateColorContext の呼び出し中に内容を読み取り、ネイティブ側へコピーします。
        internal byte[] BytesForColorContext => bytes;

        internal string ContentFingerprint
        {
            get;
        }

        internal bool HasInputTable
        {
            get;
        }
        private bool HasOutputTable
        {
            get;
        }
        internal bool CanDecode => matrix || HasInputTable;
        internal bool CanEncode => HasOutputTable || matrix && !HasInputTable;

        public bool Equals(IccRgbProfile? other)
            => ReferenceEquals(this, other) || other is not null && hash == other.hash && bytes.AsSpan().SequenceEqual(other.bytes);

        public override bool Equals(object? obj) => obj is IccRgbProfile other && Equals(other);
        public override int GetHashCode() => hash;

        public static ColorResult<IccRgbProfile> TryCreate(ReadOnlySpan<byte> data)
        {
            if (data.Length is < 132 or > 16 * 1024 * 1024)
            {
                return Unsupported("icc-profile-size");
            }

            // ヘッダーの検証と所有するバイト列の確定を同じスナップショットに対して行います。
            var bytes = data.ToArray();
            ReadOnlySpan<byte> profile = bytes;
            if (U32(profile) != profile.Length || !profile.Slice(36, 4).SequenceEqual("acsp"u8) || U32(profile[64..]) > 3)
            {
                return Unsupported("icc-profile-header");
            }
            if (!profile.Slice(16, 4).SequenceEqual("RGB "u8))
            {
                return Unsupported("icc-profile-requires-rgb");
            }

            var version = profile[8];
            if (version is not (2 or 4) || Signature(profile[12..]) is not ("scnr" or "mntr" or "prtr" or "spac")
                || Signature(profile[20..]) is not ("XYZ " or "Lab "))
            {
                return Unsupported("icc-profile-class-version-pcs");
            }

            var count = U32(profile[128..]);
            var tableEnd = 132L + 12L * count;
            if (count > 4096 || tableEnd > profile.Length)
            {
                return Unsupported("icc-profile-tag-table");
            }

            var tags = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
            for (var index = 0; index < count; index++)
            {
                var entry = profile[(132 + index * 12)..];
                var offset = U32(entry[4..]);
                var length = U32(entry[8..]);
                if (offset < tableEnd || offset % 4 != 0 || offset > profile.Length || length < 8 || length > profile.Length - offset
                    || !tags.TryAdd(Signature(entry), ((int)offset, (int)length)))
                {
                    return Unsupported("icc-profile-tag-bounds");
                }
            }

            var distinctRanges = tags.Values.Distinct().OrderBy(tag => tag.Offset);
            var previousEnd = tableEnd;
            foreach (var range in distinctRanges)
            {
                if (range.Offset < previousEnd)
                {
                    return Unsupported("icc-profile-overlapping-tags");
                }

                previousEnd = range.Offset + range.Length;
            }

            var white = FindTag(profile, tags, "wtpt");
            if (!IsXyzTag(white) || Fixed(white[12..]) <= 0)
            {
                return Unsupported("icc-profile-media-white");
            }

            var input = FindIntentTag(profile, tags, "A2B1", "A2B0");
            var output = FindIntentTag(profile, tags, "B2A1", "B2A0");
            if ((!input.IsEmpty && !IsLookupTag(input, version, input: true))
                || (!output.IsEmpty && !IsLookupTag(output, version, input: false)))
            {
                return Unsupported("icc-profile-lookup-format");
            }

            if (tags.Keys.Any(tag => tag is "cicp" or "mHC2" || tag.StartsWith("D2B", StringComparison.Ordinal)
                || tag.StartsWith("B2D", StringComparison.Ordinal)))
            {
                return Unsupported("icc-profile-hdr-or-unsupported-transform");
            }

            var matrix = Signature(profile[20..]) == "XYZ "
                && IsRgbMatrix(FindTag(profile, tags, "rXYZ"), FindTag(profile, tags, "gXYZ"), FindTag(profile, tags, "bXYZ"))
                && IsCurve(FindTag(profile, tags, "rTRC"), version)
                && IsCurve(FindTag(profile, tags, "gTRC"), version)
                && IsCurve(FindTag(profile, tags, "bTRC"), version);
            if (!matrix && input.IsEmpty && output.IsEmpty)
            {
                return Unsupported("icc-profile-rgb-transform-missing");
            }

            var name = ReadDisplayName(FindTag(profile, tags, "desc"));
            return ColorResult<IccRgbProfile>.Ok(new(bytes, name, matrix, !input.IsEmpty, !output.IsEmpty));
        }

        private static ColorResult<IccRgbProfile> Unsupported(string reason)
            => ColorResult<IccRgbProfile>.FromStatus(ColorStatus.Unsupported, reason);

        private static ReadOnlySpan<byte> FindTag(ReadOnlySpan<byte> profile,
            Dictionary<string, (int Offset, int Length)> tags, string key)
            => tags.TryGetValue(key, out var range) ? profile.Slice(range.Offset, range.Length) : default;

        private static ReadOnlySpan<byte> FindIntentTag(ReadOnlySpan<byte> profile,
            Dictionary<string, (int Offset, int Length)> tags, string relative, string perceptual)
            => FindTag(profile, tags, tags.ContainsKey(relative) ? relative : perceptual);

        private static bool IsXyzTag(ReadOnlySpan<byte> tag)
            => tag.Length >= 20 && Signature(tag) == "XYZ " && U32(tag[4..]) == 0;

        private static bool IsRgbMatrix(ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b)
        {
            if (!IsXyzTag(r) || !IsXyzTag(g) || !IsXyzTag(b))
            {
                return false;
            }

            var determinant = Fixed(r[8..]) * (Fixed(g[12..]) * Fixed(b[16..]) - Fixed(b[12..]) * Fixed(g[16..]))
                - Fixed(g[8..]) * (Fixed(r[12..]) * Fixed(b[16..]) - Fixed(b[12..]) * Fixed(r[16..]))
                + Fixed(b[8..]) * (Fixed(r[12..]) * Fixed(g[16..]) - Fixed(g[12..]) * Fixed(r[16..]));
            return Math.Abs(determinant) > 1e-12;
        }

        private static double Fixed(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data) / 65536d;

        private static bool IsCurve(ReadOnlySpan<byte> tag, int version)
        {
            if (tag.Length < 12 || U32(tag[4..]) != 0)
            {
                return false;
            }

            if (Signature(tag) == "curv")
            {
                var count = U32(tag[8..]);
                return count <= 65536 && 12L + 2L * count <= tag.Length
                    && (count != 1 || BinaryPrimitives.ReadUInt16BigEndian(tag[12..]) > 0);
            }

            if (version == 4 && Signature(tag) == "para")
            {
                var type = BinaryPrimitives.ReadUInt16BigEndian(tag[8..]);
                var terms = ParametricTermCount(type);
                return terms != 0 && 12 + 4 * terms <= tag.Length
                    && BinaryPrimitives.ReadUInt16BigEndian(tag[10..]) == 0 && Fixed(tag[12..]) > 0;
            }

            return false;
        }

        private static int ParametricTermCount(int type) => type switch
        {
            0 => 1,
            1 => 3,
            2 => 4,
            3 => 5,
            4 => 7,
            _ => 0
        };

        private static bool IsLookupTag(ReadOnlySpan<byte> tag, int version, bool input)
        {
            if (tag.Length < 32 || U32(tag[4..]) != 0 || tag[8] != 3 || tag[9] != 3)
            {
                return false;
            }

            var type = Signature(tag);
            long grid = 3L * tag[10] * tag[10] * tag[10];
            if (type == "mft1")
            {
                return tag[10] >= 2 && tag[11] == 0 && 48 + 6 * 256 + grid <= tag.Length;
            }
            if (type == "mft2" && tag.Length >= 52 && tag[10] >= 2 && tag[11] == 0)
            {
                var entriesIn = BinaryPrimitives.ReadUInt16BigEndian(tag[48..]);
                var entriesOut = BinaryPrimitives.ReadUInt16BigEndian(tag[50..]);
                return entriesIn >= 2 && entriesOut >= 2 && 52 + 6 * (entriesIn + entriesOut) + 2 * grid <= tag.Length;
            }
            if (version != 4 || type != (input ? "mAB " : "mBA ") || tag[10] != 0 || tag[11] != 0)
            {
                return false;
            }

            Span<int> offsets = stackalloc int[5];
            for (var i = 0; i < offsets.Length; i++)
            {
                var offset = U32(tag[(12 + 4 * i)..]);
                if ((i == 0 || offset != 0) && (offset < 32 || offset % 4 != 0 || offset > tag.Length - 8))
                {
                    return false;
                }

                offsets[i] = (int)offset;
            }

            for (var i = 0; i < offsets.Length; i++)
            {
                var offset = offsets[i];
                if (offset == 0)
                {
                    continue;
                }

                var end = tag.Length;
                for (var j = 0; j < offsets.Length; j++)
                {
                    // A、B、M は同じ曲線群を共有できます。
                    if (i != j && offsets[j] == offset && (i is 1 or 3 || j is 1 or 3))
                    {
                        return false;
                    }
                    if (offsets[j] > offset)
                    {
                        end = Math.Min(end, offsets[j]);
                    }
                }

                var section = tag[offset..end];
                var valid = i switch
                {
                    1 => section.Length >= 48,
                    3 => IsClut(section),
                    _ => IsCurveSet(section)
                };
                if (!valid)
                {
                    return false;
                }
            }

            return true;

            static bool IsClut(ReadOnlySpan<byte> clut)
            {
                if (clut.Length < 20 || clut[0] < 2 || clut[1] < 2 || clut[2] < 2 || clut[16] is not (1 or 2))
                {
                    return false;
                }

                return 20L + 3L * clut[0] * clut[1] * clut[2] * clut[16] <= clut.Length;
            }

            static bool IsCurveSet(ReadOnlySpan<byte> data)
            {
                for (var i = 0; i < 3; i++)
                {
                    if (!IsCurve(data, 4))
                    {
                        return false;
                    }

                    var size = Signature(data) == "curv"
                        ? 12 + 2 * (int)U32(data[8..])
                        : 12 + 4 * ParametricTermCount(BinaryPrimitives.ReadUInt16BigEndian(data[8..]));
                    if (i < 2)
                    {
                        var padded = (size + 3) & ~3;
                        if (padded > data.Length)
                        {
                            return false;
                        }

                        data = data[padded..];
                    }
                }

                return true;
            }
        }

        private static string? ReadDisplayName(ReadOnlySpan<byte> tag)
        {
            if (tag.Length < 12)
            {
                return null;
            }

            string? name = null;
            if (Signature(tag) == "desc")
            {
                var length = U32(tag[8..]);
                if (length != 0 && length <= tag.Length - 12)
                {
                    name = Encoding.ASCII.GetString(tag.Slice(12, (int)length));
                }
            }
            else if (Signature(tag) == "mluc" && tag.Length >= 16 && U32(tag[12..]) == 12)
            {
                var count = U32(tag[8..]);
                if (16L + 12L * count <= tag.Length)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var record = tag[(16 + 12 * i)..];
                        var length = U32(record[4..]);
                        var offset = U32(record[8..]);
                        if (length % 2 == 0 && offset <= tag.Length && length <= tag.Length - offset)
                        {
                            name ??= Encoding.BigEndianUnicode.GetString(tag.Slice((int)offset, (int)length));
                            if (record[..2].SequenceEqual("ja"u8) && System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja")
                            {
                                name = Encoding.BigEndianUnicode.GetString(tag.Slice((int)offset, (int)length));
                                break;
                            }
                        }
                    }
                }
            }

            name = name?.TrimEnd('\0').Trim();
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        private static uint U32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);
        private static string Signature(ReadOnlySpan<byte> data) => Encoding.ASCII.GetString(data[..4]);
    }
}

