using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Icc;
using YMM4ColorManagementPlugin.PluginApi;
using Chromaticity = YMM4ColorManagementPlugin.ColorModel.Mathematics.Chromaticity;

namespace YMM4ColorManagementPlugin.ColorModel.Definitions
{
    internal static class PrimariesDefinitionReader
    {
        /// <summary>原色と基準白から RGB→XYZ 行列を作り、逆変換が可能なことを検証します。</summary>
        internal static RgbPrimariesDefinition Read(ColorDefinitionDocument source, JsonElement root)
        {
            DefinitionSchema.RootFields(root, "red", "green", "blue", "white");
            Chromaticity Point(string name)
            {
                var point = DefinitionSchema.Required(root, name);
                DefinitionSchema.Fields(point, "x", "y");
                var x = DefinitionSchema.Number(point, "x");
                var y = DefinitionSchema.Number(point, "y");
                // xy 座標を XYZ に換算するとき、y は分母になる。
                if (y == 0)
                {
                    throw DefinitionSchema.Error("chromaticity-zero-y");
                }

                return new(x, y);
            }
            var red = Point("red");
            var green = Point("green");
            var blue = Point("blue");
            var white = Point("white");
            var matrix = RgbPrimaryMatrix.CreateRgbToXyz(red, green, blue, white);
            double[] rows = [matrix.M11, matrix.M12, matrix.M13, matrix.M21, matrix.M22, matrix.M23, matrix.M31, matrix.M32, matrix.M33];
            if (rows.Any(value => !double.IsFinite(value)))
            {
                throw DefinitionSchema.Error("primaries-matrix-nonfinite");
            }

            _ = matrix.Inverse();
            TransformChromaticity Convert(Chromaticity point) => new(point.X, point.Y);
            return new(source, new(Convert(red), Convert(green), Convert(blue), Convert(white)), rows);
        }
    }
}
