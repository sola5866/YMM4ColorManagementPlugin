using System.IO;
#if YMM4_IMAGE_INPUT
using YMM4ColorManagementPlugin.FileSource.WIC.Planning.Mathematics;
#else
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
#endif
using System.Buffers.Binary;
using System.Text;

#if YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc
#else
namespace YMM4ColorManagementPlugin.ColorModel.Icc
#endif
{

    /// <summary>対応範囲内の ICC.1 行列・TRC を読み、線形 BT.2020 に変換するための行列と曲線を返します。</summary>
    internal static class SdrMatrixTrcIccReader
    {
        private static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32BigEndian(b);
        private static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16BigEndian(b);
        private static double Fixed(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadInt32BigEndian(b) / 65536.0;
        private static string Signature(ReadOnlySpan<byte> b) => Encoding.ASCII.GetString(b[..4]);
        /// <summary>相対白が必要な経路では、メディア白、TRC の白、変換先の RGB の白が対応することも検証します。</summary>
        internal static SdrRgbColorTransform Read(byte[] profile, bool requireRelativeWhite = true)
        {
            var b = profile.AsSpan();
            if (b.Length < 132 || U32(b) != b.Length || Signature(b[36..]) != "acsp" || b[8] is not (2 or 4)
                || Signature(b[12..]) is not ("mntr" or "scnr") || Signature(b[16..]) != "RGB "
                || Signature(b[20..]) != "XYZ " || U32(b[64..]) > 3)
            {
                throw new NotSupportedException("icc-header-not-supported");
            }

            RequireD50((Fixed(b[68..]), Fixed(b[72..]), Fixed(b[76..])));
            var count = checked((int)U32(b[128..]));
            if (count < 7 || count > 4096 || b.Length - 132 < count * 12)
            {
                throw new InvalidDataException("icc-tag-table");
            }

            var tags = new Dictionary<string, (int Offset, int Length)>();
            for (var i = 0; i < count; i++)
            {
                var entry = b.Slice(132 + i * 12, 12);
                var name = Signature(entry);
                var offset = checked((int)U32(entry[4..]));
                var length = checked((int)U32(entry[8..]));
                if (offset < 132 + count * 12 || offset % 4 != 0 || length < 8 || offset > b.Length - length
                    || !tags.TryAdd(name, (offset, length)))
                {
                    throw new InvalidDataException("icc-tag-bounds-or-duplicate");
                }
                // 同じ領域を複数のタグが共有することは許す。部分的に重なる領域は拒否する。
                foreach (var previous in tags.Where(pair => pair.Key != name).Select(pair => pair.Value))
                {
                    if (offset < previous.Offset + previous.Length && previous.Offset < offset + length
                        && (previous.Offset != offset || previous.Length != length))
                    {
                        throw new InvalidDataException("icc-tag-overlap");
                    }
                }

                if (name is not ("rXYZ" or "gXYZ" or "bXYZ" or "rTRC" or "gTRC" or "bTRC" or "wtpt"
                    or "bkpt" or "chad" or "desc" or "cprt" or "dmnd" or "dmdd" or "vued" or "tech"
                    or "chrm" or "lumi" or "meas" or "view" or "meta" or "ms00"))
                {
                    throw new NotSupportedException("icc-tag-not-supported:" + name);
                }
            }
            byte[] Tag(string name)
            {
                if (!tags.TryGetValue(name, out var t))
                {
                    throw new InvalidDataException("icc-tag-missing:" + name);
                }

                return profile.AsSpan(t.Offset, t.Length).ToArray();
            }
            var mediaWhite = Xyz(Tag("wtpt"));
            if (mediaWhite.X <= 0 || mediaWhite.Y <= 0 || mediaWhite.Z <= 0)
            {
                throw new InvalidDataException("icc-media-white-invalid");
            }

            if (requireRelativeWhite)
            {
                RequireD50(mediaWhite);
            }

            var r = Xyz(Tag("rXYZ"));
            var g = Xyz(Tag("gXYZ"));
            var blue = Xyz(Tag("bXYZ"));
            var matrix = new Matrix3x3(r.X, g.X, blue.X, r.Y, g.Y, blue.Y, r.Z, g.Z, blue.Z);
            _ = matrix.Inverse();
            var curves = new[] { Curve(Tag("rTRC")), Curve(Tag("gTRC")), Curve(Tag("bTRC")) };
            if (requireRelativeWhite)
            {
                RequireD50(matrix.Transform(curves[0].Evaluate(1), curves[1].Evaluate(1), curves[2].Evaluate(1)));
            }

            var destination = SdrRgbColorTransform.PcsD50ToBt2020 * matrix;
            var white = destination.Transform(curves[0].Evaluate(1), curves[1].Evaluate(1), curves[2].Evaluate(1));
            if (requireRelativeWhite && (Math.Abs(white.X - 1) > .0003 || Math.Abs(white.Y - 1) > .0003 || Math.Abs(white.Z - 1) > .0003))
            {
                throw new NotSupportedException("icc-destination-white-not-proven");
            }

            return new(destination, curves);
        }
        private static (double X, double Y, double Z) Xyz(byte[] b)
        {
            if (b.Length != 20 || Signature(b) != "XYZ ")
            {
                throw new InvalidDataException("icc-xyz-tag");
            }

            return (Fixed(b.AsSpan(8)), Fixed(b.AsSpan(12)), Fixed(b.AsSpan(16)));
        }
        private static void RequireD50((double X, double Y, double Z) value)
        {
            // 三つの s15Fixed16 列を足したときの丸め誤差と、個別に記録された PCS 白の誤差を許容する。
            if (Math.Abs(value.X - .9642) > .0001 || Math.Abs(value.Y - 1) > .0001 || Math.Abs(value.Z - .8249) > .0001)
            {
                throw new NotSupportedException("icc-relative-white-not-proven");
            }
        }
        private static SdrRgbToneCurve Curve(byte[] data)
        {
            var b = data.AsSpan();
            SdrRgbToneCurve curve;
            if (Signature(b) == "curv")
            {
                if (b.Length < 12)
                {
                    throw new InvalidDataException("icc-curve-size");
                }

                var count = checked((int)U32(b[8..]));
                if (count > 65536 || b.Length < 12 + count * 2)
                {
                    throw new InvalidDataException("icc-curve-table");
                }

                if (count == 0)
                {
                    return SdrRgbToneCurve.Identity();
                }

                if (count == 1)
                {
                    var gamma = U16(b[12..]) / 256.0;
                    if (gamma <= 0)
                    {
                        throw new InvalidDataException("icc-curve-gamma");
                    }

                    curve = SdrRgbToneCurve.Gamma(gamma);
                }
                else
                {
                    var values = new double[count];
                    for (var i = 0; i < count; i++)
                    {
                        values[i] = U16(b[(12 + i * 2)..]) / 65535.0;
                        if (i > 0 && values[i] < values[i - 1])
                        {
                            throw new NotSupportedException("icc-curve-not-monotonic");
                        }
                    }
                    curve = SdrRgbToneCurve.Table(values);
                }
            }
            else if (Signature(b) == "para")
            {
                if (b.Length < 16)
                {
                    throw new InvalidDataException("icc-parametric-size");
                }

                var kind = U16(b[8..]);
                var count = kind switch
                {
                    0 => 1,
                    1 => 3,
                    2 => 4,
                    3 => 5,
                    4 => 7,
                    _ => throw new NotSupportedException("icc-parametric-kind")
                };
                if (b.Length < 12 + count * 4)
                {
                    throw new InvalidDataException("icc-parametric-parameters");
                }

                var p = new double[count];
                for (var i = 0; i < count; i++)
                {
                    p[i] = Fixed(b[(12 + i * 4)..]);
                }

                if (p[0] <= 0 || kind > 0 && p[1] <= 0 || kind >= 3 && (p[3] < 0 || p[4] < 0 || p[4] > 1))
                {
                    throw new NotSupportedException("icc-parametric-domain");
                }

                curve = SdrRgbToneCurve.Parametric(kind, p);
                if (kind >= 3)
                {
                    if (p[1] * p[4] + p[2] < 0)
                    {
                        throw new NotSupportedException("icc-parametric-negative-power-base");
                    }

                    var top = Math.Pow(p[1] * p[4] + p[2], p[0]) + (kind == 4 ? p[5] : 0);
                    var bottom = p[3] * p[4] + (kind == 4 ? p[6] : 0);
                    // 各枝の係数が単調でも、接続点での下向きの段差は別に検証する。
                    // 等間隔のサンプルでは捉えられない境界値も検証する。
                    RequireCurveRange(top);
                    RequireCurveRange(curve.Evaluate(1));
                    if (p[4] > 0)
                    {
                        RequireCurveRange(kind == 4 ? p[6] : 0);
                        RequireCurveRange(bottom);
                        if (top < bottom - 1e-12 || Math.Abs(top - bottom) > .0001)
                        {
                            throw new NotSupportedException("icc-parametric-discontinuity");
                        }
                    }
                }
                else if (kind > 0)
                {
                    var threshold = -p[2] / p[1];
                    var offset = kind == 2 ? p[3] : 0;
                    // べき乗側の最小値は、入力の下端か、べき乗の底がゼロになる境界にある。
                    if (threshold <= 1)
                    {
                        RequireCurveRange(threshold >= 0 ? offset : Math.Pow(p[2], p[0]) + offset);
                        RequireCurveRange(Math.Pow(p[1] + p[2], p[0]) + offset);
                    }
                    if (threshold > 0)
                    {
                        RequireCurveRange(offset);
                    }
                }
            }
            else
            {
                throw new NotSupportedException("icc-curve-type");
            }
            // TRC は 0～1 の範囲を使う。負値など範囲外の値は、色順応と行列変換の結果として保持する。
            var prior = double.NegativeInfinity;
            for (var i = 0; i <= 1024; i++)
            {
                var v = curve.Evaluate(i / 1024.0);
                RequireCurveRange(v);
                if (v < prior - 1e-12)
                {
                    throw new NotSupportedException("icc-curve-range");
                }

                prior = v;
            }
            if (Math.Abs(curve.Evaluate(0)) > 1e-5 || Math.Abs(curve.Evaluate(1) - 1) > 1e-5)
            {
                throw new NotSupportedException("icc-curve-endpoints");
            }

            return curve;
        }
        private static void RequireCurveRange(double value)
        {
            if (!double.IsFinite(value) || value < -1e-12 || value > 1 + 1e-12)
            {
                throw new NotSupportedException("icc-curve-range");
            }
        }
    }
}
