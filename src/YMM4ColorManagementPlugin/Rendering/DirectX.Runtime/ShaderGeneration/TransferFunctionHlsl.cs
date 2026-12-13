using System.Globalization;
using System.Text;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 数値計画を共通関数への呼び出しに対応付け、ケース固有の式を生成しない。
    internal static class TransferFunctionHlsl
    {
        private static readonly Lazy<string> source = new(() => ReadSource("TransferFunctions.hlsli"));
        internal static string Source => source.Value;

        internal static string Bind(ChannelCurvePlan curve, string function, bool inverse, bool stableRgb, string? gammaUniform)
        {
            var text = new StringBuilder();
            text.AppendLine($"float {function}(float x) {{");
            if (curve.SampledTransfer is { } sampled)
            {
                WriteSampled(text, sampled.DecodeSamples, inverse);
            }
            else
            {
                var argument = "x";
                if (inverse && curve.LinearUnitNits is { } unit)
                {
                    text.AppendLine($"precise float relative = x / {Number(unit)};");
                    argument = "relative";
                }

                var direction = inverse ? "Encode" : "Decode";
                var kind = curve.Function;
                var name = direction + kind;
                if (kind == TransferFunctionKind.Gamma)
                {
                    if (inverse && gammaUniform is null)
                    {
                        name = "EncodeGammaExponent";
                    }

                    var gamma = curve.Gamma ?? throw new NotSupportedException("color-program-gamma-missing");
                    argument += ", " + (gammaUniform ?? Number(inverse ? 1.0 / gamma : gamma));
                }
                else if (kind == TransferFunctionKind.Pq && !inverse && (!stableRgb || curve.LinearUnitNits is not null))
                {
                    name = "DecodePqLegacy";
                }
                else if (kind is not (TransferFunctionKind.Linear or TransferFunctionKind.Srgb or TransferFunctionKind.Pq or
                    TransferFunctionKind.Hlg or TransferFunctionKind.Bt709 or TransferFunctionKind.Bt709Scene or TransferFunctionKind.HlgScene or
                    TransferFunctionKind.SonySLog3 or TransferFunctionKind.FujifilmFLog2 or TransferFunctionKind.AppleLog or
                    TransferFunctionKind.NikonNLog or TransferFunctionKind.PanasonicVLog or TransferFunctionKind.CanonLog3))
                {
                    throw new NotSupportedException("color-program-transfer-function");
                }

                var call = $"cm_scalar_{name}({argument})";
                if (!inverse && curve.LinearUnitNits is { } scale)
                {
                    text.AppendLine($"precise float value = {call};");
                    text.AppendLine($"precise float scaled = value * {Number(scale)};");
                    text.AppendLine("return scaled;");
                }
                else
                {
                    text.AppendLine($"return {call};");
                }
            }

            text.AppendLine("}");
            return text.ToString();
        }

        private static void WriteSampled(StringBuilder text, IReadOnlyList<TransferSample> samples, bool inverse)
        {
            // 端の区間は外側へ一次延長する。節点と傾きの丸め、積と和の順を従来の変換とそろえる。
            var xs = samples.Select(sample => ScalarEncodingPreparation.Float(inverse ? sample.Linear : sample.Encoded)).ToArray();
            var ys = samples.Select(sample => ScalarEncodingPreparation.Float(inverse ? sample.Encoded : sample.Linear)).ToArray();
            WriteRange(0, xs.Length - 2);

            void WriteRange(int first, int last)
            {
                if (first == last)
                {
                    var width = (double)xs[first + 1] - xs[first];
                    var height = (double)ys[first + 1] - ys[first];
                    if (width <= 0 || height <= 0)
                    {
                        throw new NotSupportedException("color-program-sampled-order");
                    }

                    var slope = ScalarEncodingPreparation.PositiveFloat(height / width);
                    text.AppendLine($"precise float distance = x - {Number(xs[first])};");
                    text.AppendLine($"precise float rise = distance * {Number(slope)};");
                    text.AppendLine($"precise float value = {Number(ys[first])} + rise;");
                    text.AppendLine("return value;");
                    return;
                }

                int split = first + (last - first + 1) / 2;
                text.AppendLine($"[branch] if (x < {Number(xs[split])}) {{");
                WriteRange(first, split - 1);
                text.AppendLine("} else {");
                WriteRange(split, last);
                text.AppendLine("}");
            }
        }

        internal static string ReadSource(string fileName)
        {
            var assembly = typeof(TransferFunctionHlsl).Assembly;
            var resource = $"YMM4ColorManagementPlugin.Rendering.DirectX.Shaders.{fileName}";
            using var stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"Missing transfer functions: {resource}");
            using var reader = new StreamReader(stream);
            // 複数の変換を連結する場合でも、最初のプリプロセッサー指令を行の先頭に置く。
            return "\n" + string.Join('\n', reader.ReadToEnd().Split('\n')
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))) + "\n";
        }

        private static string Number(double number)
        {
            var text = number.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? text : text + ".0";
        }
    }
}
