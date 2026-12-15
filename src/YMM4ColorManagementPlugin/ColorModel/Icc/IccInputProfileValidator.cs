using System.IO;
#if YMM4_IMAGE_INPUT
using YMM4ColorManagementPlugin.FileSource.WIC.Decoding.Contracts;
#else
using YMM4ColorManagementPlugin.PluginApi.FileSource;
#endif
using System.Buffers.Binary;
using System.Text;

#if YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc
#else
namespace YMM4ColorManagementPlugin.ColorModel.Icc
#endif
{

    /// <summary>埋め込み ICC を Direct2D に渡せるか検証します。行列・TRC とルックアップではタグと基準白の受付条件が異なります。</summary>
    internal static class IccInputProfileValidator
    {
        public static void ValidateDirect2DImageProfile(byte[] profile, ImageDeviceColorModel model)
        {
            if (HasDeviceToPcsLookup(profile))
            {
                ValidateLookup(profile, model);
                return;
            }

            if (model != ImageDeviceColorModel.Rgb)
            {
                throw new InvalidDataException("icc-device-model-mismatch");
            }

            _ = SdrMatrixTrcIccReader.Read(profile, requireRelativeWhite: false);
        }
        internal static bool HasDeviceToPcsLookup(byte[] profile)
            => ReadEnvelope(profile).Keys.Any(k => k.StartsWith("A2B", StringComparison.Ordinal) || k.StartsWith("D2B", StringComparison.Ordinal));
        private static void ValidateLookup(byte[] original, ImageDeviceColorModel model)
        {
            ArgumentNullException.ThrowIfNull(original);
            var bytes = (byte[])original.Clone();
            var tags = ReadEnvelope(bytes);
            var profileClass = Signature(bytes.AsSpan(12));
            var pcs = Signature(bytes.AsSpan(20));
            if (bytes[8] != 2 || profileClass is not ("mntr" or "scnr" or "prtr") || pcs is not ("XYZ " or "Lab "))
            {
                throw new IccInputProfileUnsupportedException("icc-input-class-version-pcs");
            }

            if (!Enum.IsDefined(model) || Signature(bytes.AsSpan(16)) != (model == ImageDeviceColorModel.Rgb ? "RGB " : "CMYK"))
            {
                throw new InvalidDataException("icc-device-model-mismatch");
            }

            if (tags.Keys.Any(k => k.StartsWith("D2B", StringComparison.Ordinal) || k is "cicp" or "mHC2"))
            {
                throw new IccInputProfileUnsupportedException("icc-input-direction-or-hdr");
            }
            // デバイス値から PCS へ変換するタグは A2B1 を優先し、存在しない場合に A2B0 を使う。
            var tag = tags.ContainsKey("A2B1") ? "A2B1" : tags.ContainsKey("A2B0") ? "A2B0" : throw new IccInputProfileUnsupportedException("icc-device-to-pcs-missing");
            var value = tags[tag];
            var data = bytes.AsSpan(value.Offset, value.Length);
            if (data.Length < 52 || Signature(data) != "mft2" || U32(data[4..]) != 0 || data[8] != (model == ImageDeviceColorModel.Rgb ? 3 : 4) || data[9] != 3 || data[10] < 2 || data[11] != 0)
            {
                throw new IccInputProfileUnsupportedException("icc-input-tag-unsupported");
            }

            var inputEntries = BinaryPrimitives.ReadUInt16BigEndian(data[48..]);
            var outputEntries = BinaryPrimitives.ReadUInt16BigEndian(data[50..]);
            if (inputEntries < 2 || outputEntries < 2)
            {
                throw new InvalidDataException("icc-input-curves-invalid");
            }
            // 変換先は PCS の三成分。格子点数と各テーブルの長さから、タグに収まるか確かめる。
            long nodes = 3;
            for (var i = 0; i < data[8]; i++)
            {
                nodes = checked(nodes * data[10]);
            }

            var required = 52L + 2L * inputEntries * data[8] + 2L * nodes + 6L * outputEntries;
            if (nodes > 16 * 1024 * 1024 || required > data.Length)
            {
                throw new InvalidDataException("icc-input-table-size");
            }

            if (!tags.TryGetValue("wtpt", out var white) || white.Length < 20 || Signature(bytes.AsSpan(white.Offset)) != "XYZ ")
            {
                throw new InvalidDataException("icc-input-white-required");
            }
        }
        private readonly record struct Tag(int Offset, int Length);
        private static Dictionary<string, Tag> ReadEnvelope(byte[] bytes)
        {
            if (bytes.Length is < 132 or > 16 * 1024 * 1024 || U32(bytes) != bytes.Length || Signature(bytes.AsSpan(36)) != "acsp")
            {
                throw new InvalidDataException("icc-input-header");
            }

            var count = U32(bytes.AsSpan(128));
            if (count > 4096 || 132L + count * 12L > bytes.Length)
            {
                throw new InvalidDataException("icc-input-tag-table");
            }

            var result = new Dictionary<string, Tag>(StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var entry = bytes.AsSpan(132 + i * 12, 12);
                var offset = U32(entry[4..]);
                var length = U32(entry[8..]);
                if (offset < 132L + count * 12L || offset % 4 != 0 || length < 8 || offset > bytes.Length || length > bytes.Length - offset)
                {
                    throw new InvalidDataException("icc-input-tag-bounds");
                }

                if (!result.TryAdd(Signature(entry), new(checked((int)offset), checked((int)length))))
                {
                    throw new InvalidDataException("icc-input-duplicate-tag");
                }
            }
            return result;
        }
        private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
        private static string Signature(ReadOnlySpan<byte> bytes) => Encoding.ASCII.GetString(bytes[..4]);
    }
}
