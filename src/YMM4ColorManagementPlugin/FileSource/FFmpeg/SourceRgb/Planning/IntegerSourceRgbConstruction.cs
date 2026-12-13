using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning
{
    internal enum IntegerSourceRgbLayout
    {
        SemiPlanarYuv,
        PackedYuv,
        PackedRgb,
        PlanarYuv,
        PlanarRgb,
    }

    // PackedYuv.hlsl のテクセル内の並びを表す。
    internal enum IntegerYuvPacking : uint
    {
        None = 0,
        Yuyv = 1,
        Vuyx = 2,
        Uyvx = 3,
    }

    internal readonly record struct IntegerSourceRgbPlane(DecodedPlaneComponent Component, int Width, int Height);

    /// <summary>
    /// 許可された整数入力について、SRV の順序・必要な寸法・色とアルファのコードの復元方法を確定する。
    /// 実際に束縛するテクスチャーとビューは D3D11 側で照合する。
    /// </summary>
    internal sealed class IntegerSourceRgbConstruction
    {
        internal DecodedStorageDescriptor Source { get; }
        internal IntegerSourceRgbLayout Layout { get; }
        internal int ContainerBits { get; }
        internal uint RightShift { get; }
        internal IntegerYuvPacking Packing { get; }
        internal int AlphaCodeMaximum { get; }
        private readonly bool hasPlanarAlpha;
        private readonly ChromaReconstructionPlan chroma;

        private IntegerSourceRgbConstruction(DecodedStorageDescriptor source, ChromaReconstructionPlan chroma,
            IntegerSourceRgbLayout layout, int containerBits, uint rightShift, IntegerYuvPacking packing,
            int alphaCodeMaximum)
        {
            Source = source;
            this.chroma = chroma;
            Layout = layout;
            ContainerBits = containerBits;
            RightShift = rightShift;
            Packing = packing;
            AlphaCodeMaximum = alphaCodeMaximum;
            hasPlanarAlpha = DecodedStorageIdentity.HasPlanarAlpha(source.Storage);
        }

        internal int PlaneCount => Layout switch
        {
            IntegerSourceRgbLayout.SemiPlanarYuv => 2,
            IntegerSourceRgbLayout.PlanarYuv when hasPlanarAlpha => 4,
            IntegerSourceRgbLayout.PlanarYuv or IntegerSourceRgbLayout.PlanarRgb => 3,
            _ => 1,
        };

        internal IntegerSourceRgbPlane GetPlane(int slot)
        {
            var (component, horizontal, vertical) = (Layout, slot) switch
            {
                (IntegerSourceRgbLayout.PackedYuv, 0) => (DecodedPlaneComponent.PackedColor, chroma.HorizontalSubsampling, 1),
                (IntegerSourceRgbLayout.PackedRgb, 0) => (DecodedPlaneComponent.PackedColor, 1, 1),
                (IntegerSourceRgbLayout.SemiPlanarYuv or IntegerSourceRgbLayout.PlanarYuv, 0) => (DecodedPlaneComponent.Luma, 1, 1),
                (IntegerSourceRgbLayout.SemiPlanarYuv, 1) => (DecodedPlaneComponent.ChromaBlueRedInterleaved, chroma.HorizontalSubsampling, chroma.VerticalSubsampling),
                (IntegerSourceRgbLayout.PlanarYuv, 1) => (DecodedPlaneComponent.ChromaBlueDifference, chroma.HorizontalSubsampling, chroma.VerticalSubsampling),
                (IntegerSourceRgbLayout.PlanarYuv, 2) => (DecodedPlaneComponent.ChromaRedDifference, chroma.HorizontalSubsampling, chroma.VerticalSubsampling),
                (IntegerSourceRgbLayout.PlanarYuv, 3) when hasPlanarAlpha => (DecodedPlaneComponent.Alpha, 1, 1),
                (IntegerSourceRgbLayout.PlanarRgb, 0) => (DecodedPlaneComponent.Red, 1, 1),
                (IntegerSourceRgbLayout.PlanarRgb, 1) => (DecodedPlaneComponent.Green, 1, 1),
                (IntegerSourceRgbLayout.PlanarRgb, 2) => (DecodedPlaneComponent.Blue, 1, 1),
                _ => throw new ArgumentOutOfRangeException(nameof(slot)),
            };
            return new(component, DivideRoundUp(Source.Width, horizontal), DivideRoundUp(Source.Height, vertical));
        }

        private static int DivideRoundUp(int value, int divisor) => value / divisor + (value % divisor == 0 ? 0 : 1);

        internal static IntegerSourceRgbConstruction Create(DecodedStorageDescriptor source, ChromaReconstructionPlan chroma,
            RangeExpansionPlan range, MatrixDecodePlan matrix)
        {
            var (layout, packing) = source.Storage switch
            {
                DecodedPixelStorage.Nv12 or DecodedPixelStorage.P010 or DecodedPixelStorage.P012
                    or DecodedPixelStorage.Nv16 or DecodedPixelStorage.P210 => (IntegerSourceRgbLayout.SemiPlanarYuv, IntegerYuvPacking.None),
                DecodedPixelStorage.Yuy2 or DecodedPixelStorage.Y210 or DecodedPixelStorage.Y212 =>
                    (IntegerSourceRgbLayout.PackedYuv, IntegerYuvPacking.Yuyv),
                DecodedPixelStorage.Ayuv => (IntegerSourceRgbLayout.PackedYuv, IntegerYuvPacking.Vuyx),
                DecodedPixelStorage.Y410 or DecodedPixelStorage.Y412 => (IntegerSourceRgbLayout.PackedYuv, IntegerYuvPacking.Uyvx),
                DecodedPixelStorage.Bgra or DecodedPixelStorage.Rgba or DecodedPixelStorage.X2Bgr10Le =>
                    (IntegerSourceRgbLayout.PackedRgb, IntegerYuvPacking.None),
                DecodedPixelStorage.Yuv420P or DecodedPixelStorage.Yuv420P10Le or DecodedPixelStorage.Yuv420P12Le
                    or DecodedPixelStorage.Yuv422P or DecodedPixelStorage.Yuv422P10Le or DecodedPixelStorage.Yuv422P12Le
                    or DecodedPixelStorage.Yuv444P or DecodedPixelStorage.Yuv444P10Le or DecodedPixelStorage.Yuv444P12Le
                    or DecodedPixelStorage.Yuva444P10Le or DecodedPixelStorage.Yuva444P12Le =>
                    (IntegerSourceRgbLayout.PlanarYuv, IntegerYuvPacking.None),
                DecodedPixelStorage.Gbrp or DecodedPixelStorage.Gbrp10Le or DecodedPixelStorage.Gbrp12Le =>
                    (IntegerSourceRgbLayout.PlanarRgb, IntegerYuvPacking.None),
                _ => throw new InvalidOperationException("The validated integer storage is unavailable."),
            };
            var containerBits = source.BitDepth switch
            {
                8 => 8,
                10 when source.Storage is DecodedPixelStorage.X2Bgr10Le or DecodedPixelStorage.Y410 => 10,
                10 or 12 => 16,
                _ => throw new InvalidOperationException("The validated integer bit depth is unavailable."),
            };
            // P016 などの物理面の名前と独立に、有効ビットから MSB 揃えのシフト量を決める。
            var rightShift = layout is IntegerSourceRgbLayout.SemiPlanarYuv or IntegerSourceRgbLayout.PackedYuv
                ? checked((uint)(containerBits - source.BitDepth)) : 0u;

            var rgb = layout is IntegerSourceRgbLayout.PackedRgb or IntegerSourceRgbLayout.PlanarRgb;
            var maximumCode = (1 << source.BitDepth) - 1;
            // 黒未満・白超えを含む整数コード全域でも、除数は正で RGB の絶対値は 4 未満になる。
            if (!(range.LumaCodeRange >= 219 && range.ChromaCodeRange >= 224)
                || !(BoundCode(range.LumaCodeOffset, range.LumaCodeRange, maximumCode) < 1.1)
                || !(BoundCode(range.ChromaCodeOffset, range.ChromaCodeRange, maximumCode) < 0.58)
                || (rgb ? matrix.Policy != MatrixDecodePolicy.IdentityRgb
                    : matrix.Policy == MatrixDecodePolicy.IdentityRgb || !(matrix.Kg >= 0.587 && matrix.Kg <= 1)
                        || !(matrix.Kr >= 0 && matrix.Kr <= 1 && matrix.Kb >= 0 && matrix.Kb <= 1)
                        || (1.1 + (matrix.Kr + matrix.Kb) * 2.26) / matrix.Kg >= 4))
            {
                throw new InvalidOperationException("The integer reconstruction coefficients are outside the finite bounds.");
            }

            // 形式が許す整数コードで正規化するとアルファは [0, 1] に収まり、乗算で RGB の有限範囲は広がらない。
            // 0 は不透明として処理する指定で、シェーダーは除算やアルファ面の参照を行わない。
            var alphaBits = DecodedStorageIdentity.GetStraightAlphaBitDepth(source.Storage);
            var alphaCodeMaximum = (1 << alphaBits) - 1;
            return new(source, chroma, layout, containerBits, rightShift, packing, alphaCodeMaximum);
        }

        private static double BoundCode(double offset, double range, int maximumCode) =>
            Math.Max(Math.Abs(offset), Math.Abs(maximumCode - offset)) / range;
    }
}
