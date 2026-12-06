using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Globalization;
using System.Text;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    /// <summary>ICC の各 RGB 成分を表または数式で復号し、入力から Canonical へ変換する HLSL を生成します。</summary>
    internal static class IccEncodingHlsl
    {
        internal static string Generate(string symbol, ColorEncodingPlan plan, bool rawRgb = false)
        {
            if (plan.HasInverse)
            {
                throw new NotSupportedException("color-program-mixed-inverse-unavailable");
            }

            if (!plan.Transfer.RejectOutsideDomain)
            {
                throw new NotSupportedException("color-program-mixed-extension-unsupported");
            }

            var prefix = "cm_" + symbol;
            var source = new StringBuilder();
            if (plan.Transfer.TableData is not null)
            {
                source.AppendLine($"Texture2D<float4> {prefix}_table;");
            }

            var curves = new[] { plan.Transfer.Red, plan.Transfer.Green, plan.Transfer.Blue };
            var calls = new string[3];
            for (var channel = 0; channel < 3; channel++)
            {
                if (curves[channel].Kind == ChannelCurveKind.Table)
                {
                    TableEncodingHlsl.WriteDecodeChannel(source, prefix, channel, plan.Transfer.TableData!.Channels[channel],
                        (float)plan.Transfer.DomainMinimum, (float)plan.Transfer.DomainMaximum);
                    calls[channel] = $"{prefix}_c{channel}_decode";
                }
                else
                {
                    var suffix = "icc_" + symbol + "_c" + channel;
                    var curve = curves[channel];
                    var ast = curve.Kind == ChannelCurveKind.ScalarAst ? curve.DecodeAst! : ScalarExpression.Parse(Expression(curve)).Ast;
                    source.AppendLine(ScalarAstHlsl.Generate(ast, suffix));
                    var name = "cm_scalar_" + suffix;
                    if (rawRgb)
                    {
                        source.AppendLine($"float {name}_domain(float x){{if(!isfinite(x)||x<{Number((float)plan.Transfer.DomainMinimum)}||x>{Number((float)plan.Transfer.DomainMaximum)})return asfloat(0x7fc00000u);return {name}(x);}}");
                        name += "_domain";
                    }
                    calls[channel] = name;
                }
            }
            source.AppendLine($"float3 {prefix}_invalid() {{ return asfloat(uint3(0x7fc00000u,0x7fc00000u,0x7fc00000u)); }}");
            source.AppendLine($"bool {prefix}_decode_valid(float3 rgb) {{ return all(isfinite(rgb)) && all(rgb>={Number((float)plan.Transfer.DomainMinimum)}) && all(rgb<={Number((float)plan.Transfer.DomainMaximum)}); }}");
            source.AppendLine($"float3 {prefix}_decode(float3 rgb) {{ {(rawRgb ? "" : $"if (!{prefix}_decode_valid(rgb)) return {prefix}_invalid();")}");
            source.AppendLine($"precise float3 v=float3({calls[0]}(rgb.r),{calls[1]}(rgb.g),{calls[2]}(rgb.b))*{Number(plan.ScaleTo100Nits)};");
            source.AppendLine($"return mul(float3x3({string.Join(',', plan.RgbToCanonical.Values.Select(Number))}),v); }}");
            return source.ToString();
        }
        private static string Expression(ChannelCurvePlan curve)
        {
            string P(int index) => "(" + curve.Parameters[index].ToString("R", CultureInfo.InvariantCulture) + ")";
            if (curve.Kind == ChannelCurveKind.Identity)
            {
                return "x";
            }

            if (curve.Kind == ChannelCurveKind.Gamma)
            {
                return $"pow(x,({curve.Gamma!.Value.ToString("R", CultureInfo.InvariantCulture)}))";
            }

            if (curve.Kind == ChannelCurveKind.Srgb)
            {
                return "x<=0.04045 ? x/12.92 : pow((x+0.055)/1.055,2.4)";
            }

            if (curve.Kind != ChannelCurveKind.Parametric)
            {
                throw new NotSupportedException("color-program-curve-kind");
            }

            if (curve.ParametricType == 0)
            {
                return $"pow(x,{P(0)})";
            }

            var power = $"pow({P(1)}*x+{P(2)},{P(0)})";
            return curve.ParametricType switch
            {
                1 => $"x>=-{P(2)}/{P(1)} ? {power} : 0",
                2 => $"x>=-{P(2)}/{P(1)} ? {power}+{P(3)} : {P(3)}",
                3 => $"x>={P(4)} ? {power} : {P(3)}*x",
                4 => $"x>={P(4)} ? {power}+{P(5)} : {P(3)}*x+{P(6)}",
                _ => throw new NotSupportedException("color-program-parametric-kind")
            };
        }
        private static string Number(float value)
        {
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? text : text + ".0";
        }
    }
}
