using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>公開の伝達関数から共通シェーダー用の復号・符号化の計画を作ります。</summary>
    internal static class RgbTransferPreparation
    {
        internal static TransferPlan Create(TransferFunction transfer, (double Red, double Green, double Blue)? hlgWeights = null)
        {
            ValidateConstants(transfer);
            var sampled = transfer.Kind == TransferFunctionKind.Sampled;
            var curve = new ChannelCurvePlan(ChannelCurveKind.BuiltIn, transfer.Kind, gamma: transfer.DecodingExponent,
                sampledTransfer: sampled ? transfer : null);
            if (sampled)
            {
                var samples = transfer.DecodeSamples;
                return new(curve, curve, curve, samples[0].Encoded, samples[^1].Encoded, false, ExtensionMode.ExpressionDefined);
            }

            var preset = SharedColorPresetCatalog.GetBuiltIn().GetDocument(PresetId(transfer));
            var definition = (TransferDefinition)TypedColorDefinition.Read(preset);
            return new(curve, curve, curve, definition.Domain.Minimum, definition.Domain.Maximum, false,
                ExtensionMode.ExpressionDefined, hlg: PrepareHlg(transfer, hlgWeights));
        }

        internal static HlgOotfParameters? PrepareHlg(TransferFunction transfer, (double Red, double Green, double Blue)? hlgWeights)
        {
            var weights = hlgWeights ?? (.2627, .6780, .0593);
            return transfer.Kind == TransferFunctionKind.Hlg
                ? new(ScalarEncodingPreparation.PositiveFloat(transfer.NominalPeakNits!.Value),
                    ScalarEncodingPreparation.PositiveFloat(transfer.SystemGamma!.Value),
                    ScalarEncodingPreparation.PositiveFloat(weights.Red), ScalarEncodingPreparation.PositiveFloat(weights.Green),
                    ScalarEncodingPreparation.PositiveFloat(weights.Blue))
                : null;
        }

        // 復号・符号化の両方向が FP32 で表現できることを準備時に確認する。
        internal static void ValidateConstants(TransferFunction transfer)
        {
            if (transfer.DecodingExponent is { } exponent)
            {
                ScalarEncodingPreparation.PositiveFloat(exponent);
                ScalarEncodingPreparation.PositiveFloat(1 / exponent);
            }
            if (transfer.Kind != TransferFunctionKind.Sampled)
            {
                return;
            }

            var samples = transfer.DecodeSamples;
            // 公開グラフと個別の変換で受け入れる点数を揃える。
            if (samples.Count > 373)
            {
                throw new ArgumentException("color-expression-tree-limit");
            }

            var first = ScalarEncodingPreparation.Float(samples[0].Encoded);
            var x = first;
            var y = ScalarEncodingPreparation.Float(samples[0].Linear);
            for (int index = 1; index < samples.Count; index++)
            {
                var nextX = ScalarEncodingPreparation.Float(samples[index].Encoded);
                var nextY = ScalarEncodingPreparation.Float(samples[index].Linear);
                double width = (double)nextX - x;
                double height = (double)nextY - y;
                Slope(width, height);
                Slope(height, width);
                x = nextX;
                y = nextY;
            }
            if (!float.IsFinite(x - first))
            {
                throw new ArgumentException("color-transfer-domain-invalid");
            }
        }

        internal static string PresetId(TransferFunction transfer)
            => transfer.Kind switch
            {
                TransferFunctionKind.Linear => "linear",
                TransferFunctionKind.Srgb => "srgb",
                TransferFunctionKind.Bt709 => "bt709",
                TransferFunctionKind.Bt709Scene => "bt709-scene",
                TransferFunctionKind.Pq => "pq",
                TransferFunctionKind.Gamma => "gamma",
                TransferFunctionKind.Hlg => "hlg",
                TransferFunctionKind.HlgScene => "hlg-scene",
                TransferFunctionKind.SonySLog3 => "sony-s-log3",
                TransferFunctionKind.FujifilmFLog2 => "fujifilm-f-log2",
                TransferFunctionKind.AppleLog => "apple-log",
                TransferFunctionKind.NikonNLog => "nikon-n-log",
                TransferFunctionKind.PanasonicVLog => "panasonic-v-log",
                TransferFunctionKind.CanonLog3 => "canon-log-3",
                _ => throw new ArgumentOutOfRangeException(nameof(transfer)),
            };

        internal static TransferFunction? SceneTransfer(string preset)
            => preset switch
            {
                "bt709-scene" => TransferFunction.Bt709Scene,
                "hlg-scene" => TransferFunction.HlgScene,
                "sony-s-log3" => TransferFunction.SonySLog3,
                "fujifilm-f-log2" => TransferFunction.FujifilmFLog2,
                "apple-log" => TransferFunction.AppleLog,
                "nikon-n-log" => TransferFunction.NikonNLog,
                "panasonic-v-log" => TransferFunction.PanasonicVLog,
                "canon-log-3" => TransferFunction.CanonLog3,
                _ => null,
            };

        private static float Slope(double width, double height)
        {
            if (width <= 0 || height <= 0)
            {
                throw new NotSupportedException("伝達関数のサンプルがFP32で区別できません。");
            }

            return ScalarEncodingPreparation.PositiveFloat(height / width);
        }
    }
}
