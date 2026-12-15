#if YMM4_IMAGE_INPUT
using YMM4ColorManagementPlugin.FileSource.WIC.Planning.Mathematics;
#else
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
#endif
#if YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning.Icc
#else
namespace YMM4ColorManagementPlugin.ColorModel.Icc
#endif
{

    /// <summary>各成分を TRC で線形化し、相対白の値として線形 BT.2020 へ変換します。</summary>
    internal sealed class SdrRgbColorTransform
    {
        internal Matrix3x3 RgbToCanonical
        {
            get;
        }
        internal IReadOnlyList<SdrRgbToneCurve> Curves
        {
            get;
        }
        internal SdrRgbColorTransform(Matrix3x3 matrix, params SdrRgbToneCurve[] curves)
        {
            RgbToCanonical = matrix;
            Curves = Array.AsReadOnly((SdrRgbToneCurve[])curves.Clone());
        }
        internal (double R, double G, double B) Transform(double r, double g, double b)
        {
            var value = RgbToCanonical.Transform(Curves[0].Evaluate(r), Curves[1].Evaluate(g), Curves[2].Evaluate(b));
            return (value.X, value.Y, value.Z);
        }
        private static readonly Matrix3x3 Bt2020ToXyz = RgbPrimaryMatrix.CreateRgbToXyz(
            new(.708, .292), new(.170, .797), new(.131, .046), new(.3127, .3290));
        private static readonly Matrix3x3 SrgbToXyz = RgbPrimaryMatrix.CreateRgbToXyz(
            new(.64, .33), new(.30, .60), new(.15, .06), new(.3127, .3290));
        private static readonly Matrix3x3 Bt2020ToSrgb = SrgbToXyz.Inverse() * Bt2020ToXyz;

        internal Matrix3x3 GetLinearMatrix(bool toSrgb) => toSrgb ? Bt2020ToSrgb * RgbToCanonical : RgbToCanonical;

        // プロファイルの行列は PCS D50 に順応済みなので、ここでは D50 から BT.2020 の D65 へ順応する。
        internal static Matrix3x3 PcsD50ToBt2020
        {
            get
            {
                var bradford = new Matrix3x3(.8951, .2664, -.1614, -.7502, 1.7135, .0367, .0389, -.0685, 1.0296);
                var source = bradford.Transform(.9642, 1, .8249);
                var target = bradford.Transform(.3127 / .3290, 1, (1 - .3127 - .3290) / .3290);
                var scale = new Matrix3x3(target.X / source.X, 0, 0, 0, target.Y / source.Y, 0, 0, 0, target.Z / source.Z);
                return Bt2020ToXyz.Inverse() * bradford.Inverse() * scale * bradford;
            }
        }
        internal static SdrRgbColorTransform Srgb()
        {
            var curve = SdrRgbToneCurve.Srgb();
            return new(Bt2020ToXyz.Inverse() * SrgbToXyz, curve, curve, curve);
        }
    }
}
