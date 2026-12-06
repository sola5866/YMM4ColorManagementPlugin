using System.Numerics;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using Chromaticity = YMM4ColorManagementPlugin.ColorModel.Mathematics.Chromaticity;

namespace YMM4ColorManagementPlugin.Preview.Planning.ToneMapping
{
    internal sealed record TargetColorVolumeDescriptor(
        Matrix3x3 Bt2020ToDisplayNormalized,
        double MinLuminanceNits,
        double TargetPeakLuminanceNits,
        string Provenance,
        string GenerationKey)
    {
        private const double Epsilon = 1e-7;

        public bool Contains(Vector3 linearBt2020, double tolerance = 1e-6)
        {
            var display = ToDisplayNormalized(linearBt2020);
            return IsFinite(display)
                && display.X >= -tolerance && display.X <= 1 + tolerance
                && display.Y >= -tolerance && display.Y <= 1 + tolerance
                && display.Z >= -tolerance && display.Z <= 1 + tolerance;
        }

        public Vector3 ToDisplayNormalized(Vector3 linearBt2020)
        {
            var value = Bt2020ToDisplayNormalized.Transform(
                linearBt2020.X,
                linearBt2020.Y,
                linearBt2020.Z);
            return new Vector3((float)value.X, (float)value.Y, (float)value.Z);
        }

        public static bool TryCreate(
            PreviewDisplayRouteDecision display,
            double targetPeakNits,
            out TargetColorVolumeDescriptor? descriptor,
            out string reason)
        {
            descriptor = null;
            if (display.Route == PreviewDisplayRouteKind.Unavailable)
            {
                reason = "display-colour-volume-unavailable";
                return false;
            }
            if (!double.IsFinite(targetPeakNits) || targetPeakNits <= 0 || targetPeakNits > 10000)
            {
                reason = "target-peak-invalid";
                return false;
            }
            if (!TryChromaticity(display.Parameters.RedPrimary, out var red)
                || !TryChromaticity(display.Parameters.GreenPrimary, out var green)
                || !TryChromaticity(display.Parameters.BluePrimary, out var blue)
                || !TryChromaticity(display.Parameters.WhitePoint, out var white))
            {
                reason = "target-colour-volume-unavailable";
                return false;
            }
            if (Math.Abs(white.X - 0.3127) > 0.005 || Math.Abs(white.Y - 0.3290) > 0.005)
            {
                reason = "target-white-adaptation-unavailable";
                return false;
            }

            try
            {
                var sourceRgbToXyz = CreateRgbToXyz(
                    new Chromaticity(0.708, 0.292),
                    new Chromaticity(0.170, 0.797),
                    new Chromaticity(0.131, 0.046),
                    new Chromaticity(0.3127, 0.3290));
                var targetRgbToXyz = CreateRgbToXyz(red, green, blue, white);
                var relativeTransform = targetRgbToXyz.Inverse() * sourceRgbToXyz;
                var canonicalToTarget = 100.0 / targetPeakNits;
                var normalized = Scale(relativeTransform, canonicalToTarget);
                // 表示先の絶対黒を反映する変換は検証できていないため、相対色体積の黒を 0 nit に置く。
                // 白色点は先に D65 の許容差で確認している。
                var minLuminance = 0.0;
                descriptor = new TargetColorVolumeDescriptor(
                    normalized,
                    minLuminance,
                    targetPeakNits,
                    display.Parameters.DisplayChromaticityReason,
                    display.Generation + "|cvm|" + targetPeakNits.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture));
                if (!descriptor.Contains(Vector3.Zero, 3e-5)
                    || !descriptor.Contains(new Vector3((float)(targetPeakNits / 100.0)), 3e-5))
                {
                    descriptor = null;
                    reason = "target-colour-volume-invalid";
                    return false;
                }
                reason = "target-colour-volume-resolved";
                return true;
            }
            catch
            {
                descriptor = null;
                reason = "target-colour-volume-invalid";
                return false;
            }
        }

        private static bool TryChromaticity(Vector2? value, out Chromaticity chromaticity)
        {
            chromaticity = default;
            if (!value.HasValue
                || !float.IsFinite(value.Value.X)
                || !float.IsFinite(value.Value.Y)
                || value.Value.X < 0
                || value.Value.Y <= Epsilon
                || value.Value.X + value.Value.Y > 1.0001)
            {
                return false;
            }
            chromaticity = new Chromaticity(value.Value.X, value.Value.Y);
            return true;
        }

        private static Matrix3x3 Scale(Matrix3x3 matrix, double scale) => new(
            matrix.M11 * scale, matrix.M12 * scale, matrix.M13 * scale,
            matrix.M21 * scale, matrix.M22 * scale, matrix.M23 * scale,
            matrix.M31 * scale, matrix.M32 * scale, matrix.M33 * scale);

        private static Matrix3x3 CreateRgbToXyz(
            Chromaticity red,
            Chromaticity green,
            Chromaticity blue,
            Chromaticity white)
        {
            var primaries = new Matrix3x3(
                red.X / red.Y, green.X / green.Y, blue.X / blue.Y,
                1, 1, 1,
                (1 - red.X - red.Y) / red.Y,
                (1 - green.X - green.Y) / green.Y,
                (1 - blue.X - blue.Y) / blue.Y);
            var scale = primaries.Inverse().Transform(
                white.X / white.Y,
                1,
                (1 - white.X - white.Y) / white.Y);
            return new Matrix3x3(
                primaries.M11 * scale.X, primaries.M12 * scale.Y, primaries.M13 * scale.Z,
                primaries.M21 * scale.X, primaries.M22 * scale.Y, primaries.M23 * scale.Z,
                primaries.M31 * scale.X, primaries.M32 * scale.Y, primaries.M33 * scale.Z);
        }

        private static bool IsFinite(Vector3 value) =>
            float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    }
}
