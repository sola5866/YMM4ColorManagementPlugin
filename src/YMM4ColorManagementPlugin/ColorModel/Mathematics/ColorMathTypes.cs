using System.IO;

#if YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning.Mathematics
#else
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
#endif
{

    internal readonly record struct Chromaticity(double X, double Y);

    /// <summary>行優先の 3×3 行列です。変換は列ベクトルに対し、合成した行列の右側から適用します。</summary>
    internal readonly record struct Matrix3x3(
        double M11, double M12, double M13,
        double M21, double M22, double M23,
        double M31, double M32, double M33)
    {
        public static Matrix3x3 operator *(Matrix3x3 left, Matrix3x3 right) => new(
            left.M11 * right.M11 + left.M12 * right.M21 + left.M13 * right.M31,
            left.M11 * right.M12 + left.M12 * right.M22 + left.M13 * right.M32,
            left.M11 * right.M13 + left.M12 * right.M23 + left.M13 * right.M33,
            left.M21 * right.M11 + left.M22 * right.M21 + left.M23 * right.M31,
            left.M21 * right.M12 + left.M22 * right.M22 + left.M23 * right.M32,
            left.M21 * right.M13 + left.M22 * right.M23 + left.M23 * right.M33,
            left.M31 * right.M11 + left.M32 * right.M21 + left.M33 * right.M31,
            left.M31 * right.M12 + left.M32 * right.M22 + left.M33 * right.M32,
            left.M31 * right.M13 + left.M32 * right.M23 + left.M33 * right.M33);

        public (double X, double Y, double Z) Transform(double x, double y, double z) => (
            M11 * x + M12 * y + M13 * z,
            M21 * x + M22 * y + M23 * z,
            M31 * x + M32 * y + M33 * z);

        public Matrix3x3 Inverse()
        {
            var determinant =
                M11 * (M22 * M33 - M23 * M32)
                - M12 * (M21 * M33 - M23 * M31)
                + M13 * (M21 * M32 - M22 * M31);
            // 行列式がゼロに近い行列は、逆変換で誤差が大きくなるため拒否する。
            if (!double.IsFinite(determinant) || Math.Abs(determinant) < 1e-12)
            {
                throw new InvalidDataException("The color gamut matrix is singular.");
            }

            var inverse = 1.0 / determinant;
            return new Matrix3x3(
                (M22 * M33 - M23 * M32) * inverse,
                (M13 * M32 - M12 * M33) * inverse,
                (M12 * M23 - M13 * M22) * inverse,
                (M23 * M31 - M21 * M33) * inverse,
                (M11 * M33 - M13 * M31) * inverse,
                (M13 * M21 - M11 * M23) * inverse,
                (M21 * M32 - M22 * M31) * inverse,
                (M12 * M31 - M11 * M32) * inverse,
                (M11 * M22 - M12 * M21) * inverse);
        }
    }
}
