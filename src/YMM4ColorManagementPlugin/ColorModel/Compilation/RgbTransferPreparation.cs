using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>公開の伝達関数から共通シェーダー用の復号・符号化の式を作ります。</summary>
    internal static class RgbTransferPreparation
    {
        internal static TransferPlan Create(TransferFunction transfer)
        {
            if (transfer.Kind == TransferFunctionKind.Sampled)
            {
                var samples = transfer.DecodeSamples;
                var curve = new ChannelCurvePlan(ChannelCurveKind.ScalarAst, Sampled(samples, inverse: false),
                    Sampled(samples, inverse: true));
                return new(curve, curve, curve, samples[0].Encoded, samples[^1].Encoded, false, ExtensionMode.ExpressionDefined);
            }

            string preset = transfer.Kind switch
            {
                TransferFunctionKind.Linear => "linear",
                TransferFunctionKind.Srgb => "srgb",
                TransferFunctionKind.Bt709 => "bt709",
                TransferFunctionKind.Pq => "pq",
                TransferFunctionKind.Gamma => "gamma",
                TransferFunctionKind.Hlg => "hlg",
                _ => throw new ArgumentOutOfRangeException(nameof(transfer)),
            };
            var definition = (TransferDefinition)TypedColorDefinition.Read(SharedColorPresetCatalog.GetBuiltIn().GetDocument(preset));
            var parameters = transfer.DecodingExponent is { } exponent ? new Dictionary<string, double> { ["gamma"] = exponent } : null;
            var decode = ScalarExpression.Parse(definition.Decode, parameters).Ast;
            var encode = ScalarExpression.Parse(definition.Encode!, parameters).Ast;
            var channel = new ChannelCurvePlan(ChannelCurveKind.ScalarAst, decode, encode);
            HlgOotfParameters? hlg = transfer.Kind == TransferFunctionKind.Hlg
                ? new(ScalarEncodingPreparation.PositiveFloat(transfer.NominalPeakNits!.Value),
                    ScalarEncodingPreparation.PositiveFloat(transfer.SystemGamma!.Value), .2627f, .6780f, .0593f)
                : null;
            return new(channel, channel, channel, definition.Domain.Minimum, definition.Domain.Maximum, false,
                ExtensionMode.ExpressionDefined, hlg: hlg);
        }

        private static ScalarAstNode Sampled(IReadOnlyList<TransferSample> samples, bool inverse)
        {
            // 区間選択を二分木にし、両端の区間をそのまま外側の一次延長にも使います。
            var x = new ScalarAstNode("x", false, 0);
            var xs = samples.Select(p => ScalarEncodingPreparation.Float(inverse ? p.Linear : p.Encoded)).ToArray();
            var ys = samples.Select(p => ScalarEncodingPreparation.Float(inverse ? p.Encoded : p.Linear)).ToArray();
            return Range(0, samples.Count - 2);

            ScalarAstNode Range(int first, int last)
            {
                if (first == last)
                {
                    double width = (double)xs[first + 1] - xs[first];
                    double height = (double)ys[first + 1] - ys[first];
                    if (width <= 0 || height <= 0)
                    {
                        throw new NotSupportedException("伝達関数のサンプルがFP32で区別できません。");
                    }

                    var slope = ScalarEncodingPreparation.PositiveFloat(height / width);
                    return new("+", false, 0, Constant(ys[first]),
                        new ScalarAstNode("*", false, 0, new ScalarAstNode("-", false, 0, x, Constant(xs[first])), Constant(slope)));
                }

                int split = first + (last - first + 1) / 2;
                return new("?:", false, 0, new ScalarAstNode("<", true, 0, x, Constant(xs[split])),
                    Range(first, split - 1), Range(split, last));
            }
        }

        private static ScalarAstNode Constant(double value) => new("constant", false, value);
    }
}
