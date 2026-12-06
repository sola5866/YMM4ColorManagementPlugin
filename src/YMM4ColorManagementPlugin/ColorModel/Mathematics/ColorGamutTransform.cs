using YMM4ColorManagementPlugin.ColorModel.Presets;
namespace YMM4ColorManagementPlugin.ColorModel.Mathematics
{
    /// <summary>プリセットの原色を使い、XYZ を経由して線形 RGB の原色を変換する行列を作ります。</summary>
    internal static class ColorGamutTransform
    {
        /// <summary>両側の RGB→XYZ 行列を合成します。基準白をそろえる色順応が必要な場合は、呼び出し側で扱います。</summary>
        public static Matrix3x3 Create(ColorGamutPreset source, ColorGamutPreset destination) =>
            CreateRgbToXyz(destination).Inverse() * CreateRgbToXyz(source);

        public static Matrix3x3 CreateRgbToXyz(ColorGamutPreset gamut)
        {
            var primaries = new Matrix3x3(
                gamut.Red.X / gamut.Red.Y, gamut.Green.X / gamut.Green.Y, gamut.Blue.X / gamut.Blue.Y,
                1, 1, 1,
                (1 - gamut.Red.X - gamut.Red.Y) / gamut.Red.Y,
                (1 - gamut.Green.X - gamut.Green.Y) / gamut.Green.Y,
                (1 - gamut.Blue.X - gamut.Blue.Y) / gamut.Blue.Y);
            var whiteX = gamut.White.X / gamut.White.Y;
            var whiteZ = (1 - gamut.White.X - gamut.White.Y) / gamut.White.Y;
            var scale = primaries.Inverse().Transform(whiteX, 1, whiteZ);
            return new Matrix3x3(
                primaries.M11 * scale.X, primaries.M12 * scale.Y, primaries.M13 * scale.Z,
                primaries.M21 * scale.X, primaries.M22 * scale.Y, primaries.M23 * scale.Z,
                primaries.M31 * scale.X, primaries.M32 * scale.Y, primaries.M33 * scale.Z);
        }
    }

}
