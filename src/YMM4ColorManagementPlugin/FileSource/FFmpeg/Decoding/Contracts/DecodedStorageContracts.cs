// 復号画素の格納形式と各面の配置を定義する。

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts
{
    internal enum DecodedPixelStorage
    {
        Unknown = 0,
        Yuv420P = 1,
        Yuv420P10Le = 2,
        Nv12 = 3,
        P010 = 4,
        Yuv420P12Le = 5,
        Bgra = 6,
        Rgba = 7,
        Yuv422P = 8,
        Yuv422P10Le = 9,
        Yuv422P12Le = 10,
        Yuv444P = 11,
        Yuv444P10Le = 12,
        Yuv444P12Le = 13,
        P012 = 14,
        Yuy2 = 15,
        Y210 = 16,
        Y212 = 17,
        Ayuv = 18,
        Y410 = 19,
        Y412 = 20,
        Gbrp = 21,
        Gbrp10Le = 22,
        Gbrp12Le = 23,
        X2Bgr10Le = 24,
        Nv16 = 25,
        P210 = 26,
        Yuva444P10Le = 27,
        Yuva444P12Le = 28,
    }

    internal enum DecodedColorFamily
    {
        Unknown = 0,
        Yuv,
        Rgb,
    }

    internal static class DecodedStorageIdentity
    {
        internal static int? GetBitDepth(DecodedPixelStorage storage) => storage switch
        {
            DecodedPixelStorage.Yuv420P or DecodedPixelStorage.Nv12
                or DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
                or DecodedPixelStorage.Yuv422P or DecodedPixelStorage.Yuv444P
                or DecodedPixelStorage.Yuy2 or DecodedPixelStorage.Ayuv
                or DecodedPixelStorage.Gbrp or DecodedPixelStorage.Nv16 => 8,
            DecodedPixelStorage.Yuv420P10Le or DecodedPixelStorage.P010
                or DecodedPixelStorage.Yuv422P10Le or DecodedPixelStorage.Yuv444P10Le
                or DecodedPixelStorage.Yuva444P10Le
                or DecodedPixelStorage.Y210 or DecodedPixelStorage.Y410
                or DecodedPixelStorage.Gbrp10Le or DecodedPixelStorage.X2Bgr10Le or DecodedPixelStorage.P210 => 10,
            DecodedPixelStorage.Yuv420P12Le or DecodedPixelStorage.P012
                or DecodedPixelStorage.Yuv422P12Le or DecodedPixelStorage.Yuv444P12Le
                or DecodedPixelStorage.Yuva444P12Le
                or DecodedPixelStorage.Y212 or DecodedPixelStorage.Y412
                or DecodedPixelStorage.Gbrp12Le => 12,
            _ => null,
        };

        // アルファの有効ビット数は RGB・YUV のレンジとは独立。X2BGR10 の上位 2 bit はパディング。
        internal static int GetStraightAlphaBitDepth(DecodedPixelStorage storage) => storage switch
        {
            DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba => 8,
            DecodedPixelStorage.Yuva444P10Le => 10,
            DecodedPixelStorage.Yuva444P12Le => 12,
            _ => 0,
        };

        internal static bool HasPlanarAlpha(DecodedPixelStorage storage) =>
            storage is DecodedPixelStorage.Yuva444P10Le or DecodedPixelStorage.Yuva444P12Le;

        internal static DecodedColorFamily GetColorFamily(DecodedPixelStorage storage) => storage switch
        {
            DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba
                or DecodedPixelStorage.Gbrp or DecodedPixelStorage.Gbrp10Le
                or DecodedPixelStorage.Gbrp12Le or DecodedPixelStorage.X2Bgr10Le => DecodedColorFamily.Rgb,
            _ when GetBitDepth(storage) is not null => DecodedColorFamily.Yuv,
            _ => DecodedColorFamily.Unknown,
        };

        internal static string GetStableId(DecodedPixelStorage storage) =>
            storage switch
            {
                DecodedPixelStorage.Yuv420P => "yuv420p",
                DecodedPixelStorage.Yuv420P10Le => "yuv420p10le",
                DecodedPixelStorage.Nv12 => "nv12",
                DecodedPixelStorage.P010 => "p010",
                DecodedPixelStorage.Yuv420P12Le => "yuv420p12le",
                DecodedPixelStorage.Bgra => "bgra",
                DecodedPixelStorage.Rgba => "rgba",
                DecodedPixelStorage.Yuv422P => "yuv422p",
                DecodedPixelStorage.Yuv422P10Le => "yuv422p10le",
                DecodedPixelStorage.Yuv422P12Le => "yuv422p12le",
                DecodedPixelStorage.Yuv444P => "yuv444p",
                DecodedPixelStorage.Yuv444P10Le => "yuv444p10le",
                DecodedPixelStorage.Yuv444P12Le => "yuv444p12le",
                DecodedPixelStorage.Yuva444P10Le => "yuva444p10le",
                DecodedPixelStorage.Yuva444P12Le => "yuva444p12le",
                DecodedPixelStorage.P012 => "p012",
                DecodedPixelStorage.Yuy2 => "yuy2",
                DecodedPixelStorage.Y210 => "y210",
                DecodedPixelStorage.Y212 => "y212",
                DecodedPixelStorage.Ayuv => "ayuv",
                DecodedPixelStorage.Y410 => "y410",
                DecodedPixelStorage.Y412 => "y412",
                DecodedPixelStorage.Gbrp => "gbrp",
                DecodedPixelStorage.Gbrp10Le => "gbrp10le",
                DecodedPixelStorage.Gbrp12Le => "gbrp12le",
                DecodedPixelStorage.X2Bgr10Le => "x2bgr10le",
                DecodedPixelStorage.Nv16 => "nv16",
                DecodedPixelStorage.P210 => "p210",
                _ => throw new InvalidOperationException("Unsupported source storage."),
            };

        internal static (int Horizontal, int Vertical)? GetChromaSubsampling(DecodedPixelStorage storage) =>
            storage switch
            {
                DecodedPixelStorage.Yuv420P or DecodedPixelStorage.Yuv420P10Le
                    or DecodedPixelStorage.Yuv420P12Le or DecodedPixelStorage.Nv12
                    or DecodedPixelStorage.P010 or DecodedPixelStorage.P012 => (2, 2),
                DecodedPixelStorage.Yuv422P or DecodedPixelStorage.Yuv422P10Le
                    or DecodedPixelStorage.Yuv422P12Le or DecodedPixelStorage.Yuy2
                    or DecodedPixelStorage.Y210 or DecodedPixelStorage.Y212
                    or DecodedPixelStorage.Nv16 or DecodedPixelStorage.P210 => (2, 1),
                DecodedPixelStorage.Yuv444P or DecodedPixelStorage.Yuv444P10Le
                    or DecodedPixelStorage.Yuv444P12Le or DecodedPixelStorage.Ayuv
                    or DecodedPixelStorage.Yuva444P10Le or DecodedPixelStorage.Yuva444P12Le
                    or DecodedPixelStorage.Y410 or DecodedPixelStorage.Y412 => (1, 1),
                _ => null,
            };

        internal static bool IsSemiPlanar(DecodedPixelStorage storage) =>
            storage is DecodedPixelStorage.Nv12 or DecodedPixelStorage.P010 or DecodedPixelStorage.P012
                or DecodedPixelStorage.Nv16 or DecodedPixelStorage.P210;
    }

    internal enum ChromaLocation
    {
        Unknown = 0,
        Center = 1,
        Left = 2,
        TopLeft = 3,
        Top = 4,
        BottomLeft = 5,
        Bottom = 6,
    }

    internal enum ChromaLocationOrigin
    {
        Unresolved,
        Frame,
        Stream,
        Decoder,
        CodecDefault,
        ApplicationAssumption,
        Jfif,
    }

    /// <summary>
    /// 復号画素の形式と寸法を、色差位置の観測値とともに保持する。
    /// </summary>
    internal sealed record DecodedStorageDescriptor(
        DecodedPixelStorage Storage,
        int BitDepth,
        ChromaLocation ChromaLocation,
        int Width,
        int Height)
    {
        // 各情報源で観測した色差位置は、再構成で採用する位置と分けて保持する。
        internal ChromaLocation FrameChromaLocation { get; init; } = ChromaLocation.Unknown;
        internal ChromaLocation StreamChromaLocation { get; init; } = ChromaLocation.Unknown;
        internal ChromaLocation DecoderChromaLocation { get; init; } = ChromaLocation.Unknown;
        internal bool IsAv1ChromaLocationAssumedCenter
        {
            get; init;
        }
        internal ChromaLocationOrigin ChromaLocationOrigin
        {
            get; init;
        }
        internal string? ChromaLocationRule
        {
            get; init;
        }
        internal bool IsInterlaced
        {
            get; init;
        }

        internal bool HasSameVisibleStorageAs(DecodedStorageDescriptor other) =>
            other is not null
            && Storage == other.Storage
            && BitDepth == other.BitDepth
            && ChromaLocation == other.ChromaLocation
            && Width == other.Width
            && Height == other.Height;
    }

    internal enum DecodedPlaneComponent
    {
        Unknown = 0,
        Luma,
        ChromaBlueDifference,
        ChromaRedDifference,
        ChromaBlueRedInterleaved,
        Alpha,
        PackedColor,
        Green,
        Blue,
        Red,
    }

    internal enum DecodedSampleAlignment
    {
        Unknown = 0,
        LeastSignificantBits,
        MostSignificantBits,
    }

    internal sealed record DecodedCpuPlaneDescriptor(
        DecodedPlaneComponent Component,
        int SampleBits,
        int ContainerBits,
        DecodedSampleAlignment Alignment,
        int HorizontalSubsampling,
        int VerticalSubsampling,
        int Offset,
        int Stride,
        int RowBytes,
        int Rows,
        int Length);
}
