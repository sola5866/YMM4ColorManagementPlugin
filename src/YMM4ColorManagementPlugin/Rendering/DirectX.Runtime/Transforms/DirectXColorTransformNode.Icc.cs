using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;
using NativeColorManagement = Vortice.Direct2D1.Effects.ColorManagement;
using ColorMath = YMM4ColorManagementPlugin.ColorModel.Mathematics;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed partial class DirectXColorTransformNode
    {
        // D2D の相対測色は変換先の RGB 範囲に収める。BT.2020 に直接変換すると
        // Display P3 の赤で負の青が失われるため、D50 の広い線形 RGB を経由する。
        private static readonly RgbGamut iccBridgeGamut = new(
            RgbPrimaries.FromXy(new(.7347, .2653), new(.1596, .8404), new(.0366, .0001)), WhitePoint.D50);
        private static readonly ColorMath.Matrix3x3 xyzToBridge = CreateXyzToBridge();
        private static readonly ConditionalWeakTable<IccRgbProfile, IccDirections> iccDirections = new();

        private static ColorMath.Matrix3x3 CreateXyzToBridge()
        {
            var primaries = iccBridgeGamut.Primaries;
            return ColorMath.RgbPrimaryMatrix.CreateRgbToXyz(Xy(primaries.Red), Xy(primaries.Green), Xy(primaries.Blue),
                Xy(iccBridgeGamut.WhitePoint.Value)).Inverse();

            static ColorMath.Chromaticity Xy(Chromaticity value) => new(value.X, value.Y);
        }

        private static ColorSpace NumericSpace(FrameColor color) => color switch
        {
            RgbFrameColor rgb => rgb.ColorSpace,
            IccRgbFrameColor icc => ColorSpace.Rgb(iccBridgeGamut, TransferFunction.Linear, icc.Luminance),
            _ => throw new NotSupportedException("graph-rgb-space"),
        };

        private ID2D1Image BindIcc(ID2D1Image input, IccRgbProfile profile, bool encode)
        {
            ref var transform = ref (encode ? ref encodeIcc : ref decodeIcc);
            ref var assignedProfile = ref (encode ? ref encodeProfile : ref decodeProfile);
            if (transform is null)
            {
                transform = new NativeColorManagement(context)
                {
                    SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                    DestinationRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                    AlphaMode = ColorManagementAlphaMode.Premultiplied,
                    Quality = ColormanagementQuality.Best,
                };
                transform.SetValue((int)Property.Precision, BufferPrecision.PerChannel32Float);
            }

            if (!Equals(assignedProfile, profile))
            {
                iccBridge ??= CreateIccBridge();
                using var profileContext = session.GetOrCreateIdentity().BorrowIccContext(context, profile);
                transform.SourceColorContext = encode ? iccBridge : profileContext;
                transform.DestinationColorContext = encode ? profileContext : iccBridge;
                assignedProfile = profile;
            }

            transform.SetInput(0, input, true);
            return transform.Output;
        }

        private ID2D1ColorContext CreateIccBridge()
        {
            using var modern = context.QueryInterface<ID2D1DeviceContext5>();
            var primaries = iccBridgeGamut.Primaries;
            var white = iccBridgeGamut.WhitePoint.Value;
            var profile = new SimpleColorProfile
            {
                RedPrimary = Xy(primaries.Red),
                GreenPrimary = Xy(primaries.Green),
                BluePrimary = Xy(primaries.Blue),
                WhitePointXZ = new((float)(white.X / white.Y), (float)((1 - white.X - white.Y) / white.Y)),
                Gamma = Gamma1.G10,
            };
            return modern.CreateColorContextFromSimpleColorProfile(ref profile);

            static Vector2 Xy(Chromaticity xy) => new((float)xy.X, (float)xy.Y);
        }

        private void ClearIccInputs()
        {
            encodeIcc?.SetInput(0, null, true);
            decodeIcc?.SetInput(0, null, true);
        }

        private static bool CanUseIcc(IccRgbProfile profile, bool encode)
        {
            var directions = iccDirections.GetValue(profile, InspectIcc);
            return encode ? directions.Encode : directions.Decode;
        }

        private static IccDirections InspectIcc(IccRgbProfile profile)
        {
            // IccRgbProfile がタグの書式と範囲を検証済み。ここでは D2D 経由で
            // PCS の値を欠けずに搬送できる変換に限り、方向別に受け入れる。
            ReadOnlySpan<byte> bytes = profile.BytesForColorContext;
            if (!profile.CanDecode || !bytes.Slice(20, 4).SequenceEqual("XYZ "u8))
            {
                return IccDirections.Unsupported;
            }

            var white = ReadTag(bytes, "wtpt"u8);
            if (Math.Abs(Fixed(white[8..]) - .9642) > .001 || Math.Abs(Fixed(white[12..]) - 1) > .001
                || Math.Abs(Fixed(white[16..]) - .8249) > .001)
            {
                return IccDirections.Unsupported;
            }

            if (!ReadTag(bytes, "A2B1"u8).IsEmpty || !ReadTag(bytes, "A2B0"u8).IsEmpty)
            {
                return IccDirections.Unsupported;
            }

            var r = ReadTag(bytes, "rXYZ"u8);
            var g = ReadTag(bytes, "gXYZ"u8);
            var b = ReadTag(bytes, "bXYZ"u8);
            var redCurve = ReadTag(bytes, "rTRC"u8);
            var greenCurve = ReadTag(bytes, "gTRC"u8);
            var blueCurve = ReadTag(bytes, "bTRC"u8);
            if (r.Length < 20 || g.Length < 20 || b.Length < 20
                || !IsBoundedCurve(redCurve) || !IsBoundedCurve(greenCurve) || !IsBoundedCurve(blueCurve))
            {
                return IccDirections.Unsupported;
            }

            // 有界の各 TRC と行列の組は RGB 立方体の線形像に収まる。
            // 8 頂点が線形中間色の立方体内なら、その内側も D2D でクリップされない。
            for (var vertex = 0; vertex < 8; vertex++)
            {
                var x = Component(vertex, r[8..], g[8..], b[8..]);
                var y = Component(vertex, r[12..], g[12..], b[12..]);
                var z = Component(vertex, r[16..], g[16..], b[16..]);
                if (!IsInsideBridge(x, y, z))
                {
                    return IccDirections.Unsupported;
                }
            }

            bool alternateOutput = !ReadTag(bytes, "B2A1"u8).IsEmpty || !ReadTag(bytes, "B2A0"u8).IsEmpty;
            return new(true, !alternateOutput);

            static double Component(int vertex, ReadOnlySpan<byte> r, ReadOnlySpan<byte> g, ReadOnlySpan<byte> b)
                => ((vertex & 1) != 0 ? Fixed(r) : 0) + ((vertex & 2) != 0 ? Fixed(g) : 0) + ((vertex & 4) != 0 ? Fixed(b) : 0);
        }

        private static bool IsBoundedCurve(ReadOnlySpan<byte> curve)
        {
            if (curve.Length < 12)
            {
                return false;
            }

            if (curve[..4].SequenceEqual("curv"u8))
            {
                var count = BinaryPrimitives.ReadUInt32BigEndian(curve[8..]);
                return count == 0 || count == 1 && BinaryPrimitives.ReadUInt16BigEndian(curve[12..]) > 0;
            }

            if (!curve[..4].SequenceEqual("para"u8))
            {
                return false;
            }

            int kind = BinaryPrimitives.ReadUInt16BigEndian(curve[8..]);
            if (kind == 0)
            {
                return Fixed(curve[12..]) > 0;
            }

            if (kind != 4)
            {
                return false;
            }

            var gamma = Fixed(curve[12..]);
            var a = Fixed(curve[16..]);
            var b = Fixed(curve[20..]);
            var c = Fixed(curve[24..]);
            var threshold = Fixed(curve[28..]);
            var e = Fixed(curve[32..]);
            var f = Fixed(curve[36..]);
            return gamma > 0 && a > 0 && c > 0 && threshold is > 0 and < 1 && a * threshold + b >= 0
                && f is >= 0 and < .001 && Math.Pow(a + b, gamma) + e <= 1.001
                && Math.Abs(Math.Pow(a * threshold + b, gamma) + e - (c * threshold + f)) < .001;
        }

        private static bool IsInsideBridge(double x, double y, double z)
        {
            var value = xyzToBridge.Transform(x, y, z);
            return InGamut(value.X) && InGamut(value.Y) && InGamut(value.Z);

            // 白色点の丸め差と Display P3 の赤で実測した小さな負の PCS 成分を許容する。
            static bool InGamut(double component) => component is >= -.002 and <= 1.002;
        }

        private static ReadOnlySpan<byte> ReadTag(ReadOnlySpan<byte> profile, ReadOnlySpan<byte> signature)
        {
            var count = BinaryPrimitives.ReadInt32BigEndian(profile[128..]);
            for (var i = 0; i < count; i++)
            {
                var entry = profile[(132 + 12 * i)..];
                if (entry[..4].SequenceEqual(signature))
                {
                    var offset = BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
                    var length = BinaryPrimitives.ReadInt32BigEndian(entry[8..]);
                    return profile.Slice(offset, length);
                }
            }

            return default;
        }

        private static double Fixed(ReadOnlySpan<byte> sample) => BinaryPrimitives.ReadInt32BigEndian(sample) / 65536d;

        private sealed record IccDirections(bool Decode, bool Encode)
        {
            internal static readonly IccDirections Unsupported = new(false, false);
        }
    }
}
