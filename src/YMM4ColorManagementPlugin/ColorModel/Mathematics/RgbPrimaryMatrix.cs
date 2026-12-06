#if YMM4_IMAGE_INPUT
namespace YMM4ColorManagementPlugin.FileSource.WIC.Planning.Mathematics
#else
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
#endif
{

    /// <summary>原色の xy 座標から、指定した基準白に対する RGB→XYZ 行列を作ります。</summary>
    internal static class RgbPrimaryMatrix
    {
        internal static Matrix3x3 CreateRgbToXyz(Chromaticity red, Chromaticity green,
            Chromaticity blue, Chromaticity white)
        {
            var primaries = new Matrix3x3(
                red.X / red.Y, green.X / green.Y, blue.X / blue.Y,
                1, 1, 1,
                (1 - red.X - red.Y) / red.Y,
                (1 - green.X - green.Y) / green.Y,
                (1 - blue.X - blue.Y) / blue.Y);
            var whiteX = white.X / white.Y;
            var whiteZ = (1 - white.X - white.Y) / white.Y;
            // RGB の各成分が 1 のとき、XYZ の Y が 1 の基準白になるように各列を調整する。
            var scale = primaries.Inverse().Transform(whiteX, 1, whiteZ);
            return new Matrix3x3(
                primaries.M11 * scale.X, primaries.M12 * scale.Y, primaries.M13 * scale.Z,
                primaries.M21 * scale.X, primaries.M22 * scale.Y, primaries.M23 * scale.Z,
                primaries.M31 * scale.X, primaries.M32 * scale.Y, primaries.M33 * scale.Z);
        }
    }
}
