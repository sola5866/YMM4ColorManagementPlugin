using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

#if YMM4_CST_STANDALONE

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
#endif
{

    /// <summary>線形 BT.2020 RGB を PQ で正規化した値から引く、不変の 3 次元トーンテーブルです。</summary>
    internal sealed class PqIndexedRgbToneLut
    {
        private readonly byte[] pixels;

        private PqIndexedRgbToneLut(int size, byte[] pixels, float maximumRgb)
        {
            Size = size;
            this.pixels = pixels;
            MaximumRgb = maximumRgb;
        }

        public int Size
        {
            get;
        }
        internal int ByteCount => pixels.Length;
        internal float MaximumRgb
        {
            get;
        }
        internal GCHandle PinPixels() => GCHandle.Alloc(pixels, GCHandleType.Pinned);
        internal byte[] CopyPixels() => (byte[])pixels.Clone();
        // CreateResourceTexture は同期的にコピーする。テーブル値は生成後に変更しない。
        internal byte[] BytesForResourceTexture => pixels;

        /// <summary>
        /// 現在位置からテーブルを一つ読み、ストリームは開いたまま返します。先頭の 4 バイトは、
        /// 各辺の点数（2～256）を表すリトルエンディアン整数です。点は R、G、B の順に添字が速く進みます。
        /// 各点の 4 成分はリトルエンディアンの binary16 です。RGB は出力基準白を 1 とした非負の線形 BT.2020 です。
        /// 第 4 成分は予約済みで、アルファには素材フレームの値を使います。末尾はストリームの終端です。
        /// </summary>
        public static PqIndexedRgbToneLut ReadPackedRgba16(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            Span<byte> header = stackalloc byte[4];
            stream.ReadExactly(header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (size is < 2 or > 256)
            {
                throw new InvalidDataException("PQ-indexed RGB LUT edge length must be between 2 and 256.");
            }

            int byteCount = checked(8 * size * size * size);
            if (stream.CanSeek && stream.Length - stream.Position != byteCount)
            {
                throw new InvalidDataException("PQ-indexed RGB LUT payload length does not match the edge length.");
            }

            var data = new byte[byteCount];
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1)
            {
                throw new InvalidDataException("Unexpected data after the PQ-indexed RGB LUT payload.");
            }

            float maximum = 0;
            for (int offset = 0; offset < data.Length; offset += 2)
            {
                float value = (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2)));
                bool rgb = (offset & 7) != 6;
                if (!float.IsFinite(value) || rgb && value < 0)
                {
                    throw new InvalidDataException("PQ-indexed RGB LUT requires finite samples and nonnegative RGB.");
                }

                if (rgb)
                {
                    maximum = Math.Max(maximum, value);
                }
            }
            return new(size, data, maximum);
        }
    }

    /// <summary>ストレートアルファの線形 BT.2020 RGB に PQ を添字とする LUT を適用し、出力基準白の値に合わせます。</summary>
    internal sealed record PqIndexedRgbToneMapping
    {
        /// <summary>変換で参照する不変のテーブルです。</summary>
        public PqIndexedRgbToneLut Data
        {
            get;
        }
        internal float Peak
        {
            get;
        }
        internal float White
        {
            get;
        }

        public double InputPeakNits
        {
            get;
        }
        public double OutputWhiteNits
        {
            get;
        }

        /// <summary>
        /// 入力ピークの単位は nit で、範囲は 1～10,000 です。参照前に各成分をピーク以下に制限し、
        /// 0 とピークに対応する PQ 値をテーブルの最初と最後の点に合わせます。
        /// </summary>
        public PqIndexedRgbToneMapping(PqIndexedRgbToneLut table, double inputPeakNits, double outputWhiteNits)
        {
            ArgumentNullException.ThrowIfNull(table);
            if (!double.IsFinite(inputPeakNits) || inputPeakNits is < 1 or > 10000)
            {
                throw new ArgumentOutOfRangeException(nameof(inputPeakNits));
            }

            var white = (float)(outputWhiteNits / 100);
            if (!float.IsNormal(white) || white <= 0 || (double)table.MaximumRgb * white * 1.00001 > float.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(outputWhiteNits));
            }

            Data = table;
            InputPeakNits = inputPeakNits;
            OutputWhiteNits = outputWhiteNits;
            Peak = (float)(inputPeakNits / 100);
            White = white;
        }
    }
}
