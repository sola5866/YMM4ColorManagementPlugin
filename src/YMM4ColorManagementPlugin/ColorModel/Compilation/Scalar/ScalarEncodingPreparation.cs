using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar
{
    /// <summary>伝達関数の係数、基準カラースペースとの変換行列、100 nit 単位への倍率を組み立てます。</summary>
    internal sealed record ScalarEncodingPreparation(ChannelCurvePlan Curve,
        float[] RgbToCanonical, float[] CanonicalToRgb, float Scale, HlgOotfParameters? Hlg,
        float DomainMinimum, float DomainMaximum, bool RejectOutsideDomain)
    {
        private static readonly TransformPrimaries CanonicalPrimaries = new(new(.708, .292), new(.170, .797), new(.131, .046), new(.3127, .3290));
        private static readonly TransformPrimaries Bt709Primaries = new(new(.64, .33), new(.30, .60), new(.15, .06), new(.3127, .3290));
        private static readonly Matrix3x3 Identity = new(1, 0, 0, 0, 1, 0, 0, 0, 1);

        internal static ScalarEncodingPreparation Create(RgbPrimariesDefinition primaries, TransferDefinition transfer,
            HlgVectorDefinition? vector, EncodingParameters parameters, bool requireInverse)
        {
            if (requireInverse && !transfer.HasInverse)
            {
                throw ColorEncodingCompiler.Error("inverse-unavailable");
            }

            var exponent = SharedColorPresetCatalog.ResolveParameters(transfer, parameters.TransferParameters);
            var samples = transfer.SampledTransfer;
            if (samples is not null)
            {
                if (transfer.LinearUnitNits is { } unit)
                {
                    samples = TransferFunction.FromDecodeSamples(samples.DecodeSamples.Select(point => point with { Linear = point.Linear * unit }));
                }
                RgbTransferPreparation.ValidateConstants(samples);
            }
            var curve = new ChannelCurvePlan(ChannelCurveKind.BuiltIn, transfer.Kind, transfer.HasInverse, exponent,
                linearUnitNits: samples is null ? transfer.LinearUnitNits : null, sampledTransfer: samples);
            if (transfer.Unit != ColorLinearUnit.SceneRelative && parameters.SceneUnitNits is not null)
            {
                throw ColorEncodingCompiler.Error("scene-unit-unexpected");
            }

            if (vector is null && (parameters.HlgPeakNits is not null || parameters.HlgSystemGamma is not null))
            {
                throw ColorEncodingCompiler.Error("hlg-parameters-unexpected");
            }
            // HLG OOTF は正規化されたシーン値を受け取る。絶対輝度への倍率は OOTF のピーク輝度を 100 nit で割って得る。
            if (vector is not null && (transfer.SceneUnitNits != 100 || parameters.SceneUnitNits is not null))
            {
                throw ColorEncodingCompiler.Error("hlg-normalized-scene-required");
            }

            var scale = PositiveFloat(transfer.Unit switch
            {
                ColorLinearUnit.RelativeWhite => parameters.SdrWhiteNits / 100,
                ColorLinearUnit.AbsoluteNits => .01,
                ColorLinearUnit.SceneRelative => (parameters.SceneUnitNits ?? transfer.SceneUnitNits!.Value) / 100,
                _ => throw ColorEncodingCompiler.Error("linear-unit-unsupported")
            });
            _ = PositiveFloat(1.0 / scale);
            var source = Matrix(primaries.RgbToXyz);
            var (forward, inverse) = PrepareMatrices(primaries);
            HlgOotfParameters? hlg = null;
            if (vector is not null)
            {
                var peak = PositiveFloat(parameters.HlgPeakNits ?? vector.PeakNits);
                var gamma = PositiveFloat(parameters.HlgSystemGamma ?? vector.SystemGamma);
                _ = PositiveFloat((double)peak / 100);
                _ = PositiveFloat(100.0 / peak);
                _ = PositiveFloat(1.0 / gamma);
                var (red, green, blue) = HlgWeights(primaries);
                hlg = new(peak, gamma, PositiveFloat(red), PositiveFloat(green), PositiveFloat(blue));
            }
            var minimum = Float(transfer.Domain.Minimum);
            var maximum = Float(transfer.Domain.Maximum);
            if (minimum >= maximum || !float.IsFinite(maximum - minimum))
            {
                throw ColorEncodingCompiler.Error("domain-float32-collapse");
            }

            return new(curve, forward, inverse, scale, hlg, minimum, maximum,
                transfer.Extension == ScalarExtensionPolicy.Reject);
        }
        internal static float Float(double value)
        {
            if (!float.IsFinite((float)value) || value != 0 && (float)value == 0)
            {
                throw new FormatException("color-expression-constant-outside-float32");
            }
            return (float)value;
        }
        internal static float PositiveFloat(double value)
        {
            var converted = Float(value);
            if (converted <= 0)
            {
                throw ColorEncodingCompiler.Error("positive-float32-required");
            }

            return converted;
        }

        internal static bool SupportsHlg(RgbPrimariesDefinition primaries)
        {
            var (red, green, blue) = HlgWeights(primaries);
            return IsPositive(red) && IsPositive(green) && IsPositive(blue);

            static bool IsPositive(double weight) => float.IsFinite((float)weight) && (float)weight > 0;
        }

        // BT.2020 と BT.709 には、原色行列の Y 係数とは別に既定の丸め済み係数を使う。
        private static (double Red, double Green, double Blue) HlgWeights(RgbPrimariesDefinition primaries)
            => HlgWeights(primaries.Primaries, Matrix(primaries.RgbToXyz));

        internal static (double Red, double Green, double Blue) HlgWeights(TransformPrimaries primaries, Matrix3x3 matrix)
            => primaries == CanonicalPrimaries ? (.2627, .6780, .0593)
                : primaries == Bt709Primaries ? (.2126, .7152, .0722)
                : (matrix.M21, matrix.M22, matrix.M23);

        internal static Matrix3x3 Matrix(IReadOnlyList<double> values) => new(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8]);
        internal static (float[] Forward, float[] Inverse) PrepareMatrices(RgbPrimariesDefinition primaries)
            => PrepareMatrices(primaries.Primaries, Matrix(primaries.RgbToXyz));

        internal static (float[] Forward, float[] Inverse) PrepareMatrices(TransformPrimaries primaries, Matrix3x3 source)
        {
            if (primaries == CanonicalPrimaries)
            {
                float[] identity = [1, 0, 0, 0, 1, 0, 0, 0, 1];
                return (identity, [.. identity]);
            }

            var canonical = RgbPrimaryMatrix.CreateRgbToXyz(new(.708, .292), new(.170, .797), new(.131, .046), new(.3127, .3290));
            var adaptation = Matrix(PrepareAdaptation(primaries.White));
            var forward = Rows(canonical.Inverse() * adaptation * source);
            var inverse = Rows(source.Inverse() * adaptation.Inverse() * canonical);
            // FP32 に丸めた後の行列も逆変換できることを確認する。
            _ = Matrix(forward.Select(value => (double)value).ToArray()).Inverse();
            _ = Matrix(inverse.Select(value => (double)value).ToArray()).Inverse();
            return (forward, inverse);
        }
        // 入力の行列は定義が指定する基準白に対応する。ICC からは PCS D50 に順応済みの列を渡す。
        internal static double[] PrepareAdaptation(TransformChromaticity white)
        {
            Matrix3x3 adaptation;
            if (white == CanonicalPrimaries.White)
            {
                adaptation = Identity;
            }
            else
            {
                var bradford = new Matrix3x3(.8951, .2664, -.1614, -.7502, 1.7135, .0367, .0389, -.0685, 1.0296);
                var source = bradford.Transform(white.X / white.Y, 1, (1 - white.X - white.Y) / white.Y);
                var target = bradford.Transform(.3127 / .3290, 1, (1 - .3127 - .3290) / .3290);
                if (!double.IsFinite(source.X) || !double.IsFinite(source.Y) || !double.IsFinite(source.Z)
                    || source.X == 0 || source.Y == 0 || source.Z == 0)
                {
                    throw ColorEncodingCompiler.Error("white-adaptation-unavailable");
                }

                var scale = new Matrix3x3(target.X / source.X, 0, 0, 0, target.Y / source.Y, 0, 0, 0, target.Z / source.Z);
                adaptation = bradford.Inverse() * scale * bradford;
                _ = adaptation.Inverse();
            }
            double[] rows = [adaptation.M11, adaptation.M12, adaptation.M13, adaptation.M21, adaptation.M22, adaptation.M23,
                adaptation.M31, adaptation.M32, adaptation.M33];
            if (rows.Any(value => !double.IsFinite(value)))
            {
                throw ColorEncodingCompiler.Error("white-adaptation-nonfinite");
            }

            return rows;
        }
        private static float[] Rows(Matrix3x3 matrix) => new[] { matrix.M11, matrix.M12, matrix.M13, matrix.M21, matrix.M22, matrix.M23, matrix.M31, matrix.M32, matrix.M33 }.Select(Float).ToArray();
    }
}
