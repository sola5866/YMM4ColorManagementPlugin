using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Globalization;
using System.Text;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class ScalarEncodingHlsl
    {
        internal sealed record Uniforms(string ToCanonical, string FromCanonical, string Scale, string HlgPeak, string HlgGamma, string HlgWeights,
            string? Gamma = null);
        internal static string Generate(string symbol, ColorEncodingPlan p, bool stableRgb = false)
            => GenerateCore(symbol, p, stableRgb, null);
        internal static string GenerateUniform(string symbol, ColorEncodingPlan p, Uniforms uniforms) => GenerateCore(symbol, p, true, uniforms);
        private static string GenerateCore(string symbol, ColorEncodingPlan p, bool stableRgb, Uniforms? u)
        {
            var suffix = "v_" + symbol;
            var prefix = "cm_" + symbol;
            var curve = p.Transfer.Red;
            var b = new StringBuilder(u is null ? TransferFunctionHlsl.Source : "")
                .Append(TransferFunctionHlsl.Bind(curve, $"cm_scalar_{suffix}_decode", inverse: false, stableRgb, u?.Gamma));
            if (curve.HasInverse)
            {
                b.Append(TransferFunctionHlsl.Bind(curve, $"cm_scalar_{suffix}_encode", inverse: true, stableRgb, u?.Gamma));
            }

            if (p.Transfer.Hlg is { } vector)
            {
                var weights = u?.HlgWeights ?? $"float3({Number(vector.RedLuma)},{Number(vector.GreenLuma)},{Number(vector.BlueLuma)})";
                // 入力を配置する側も、すでに線形の画素に基準と目標の OOTF を組み合わせる。
                // 共通の定義で負値の拡張を維持する。
                b.AppendLine($"float3 {prefix}_hlg_ootf(float3 scene, float peak, float gamma) {{");
                b.AppendLine($"precise float n = dot({weights},abs(scene));");
                b.AppendLine("[branch] if (n == 0.0) return 0.0; return (peak / 100.0) * scene * pow(n,gamma-1.0); }");
                b.AppendLine($"float3 {prefix}_hlg_inverse_ootf(float3 rgbLinear, float peak, float gamma) {{");
                b.AppendLine($"precise float3 q = rgbLinear / (peak / 100.0); precise float n = dot({weights},abs(q));");
                b.AppendLine("[branch] if (n == 0.0) return 0.0; return q * pow(n,1.0/gamma-1.0); }");
            }
            b.AppendLine($"float3 {prefix}_invalid() {{ return asfloat(uint3(0x7fc00000u,0x7fc00000u,0x7fc00000u)); }}");
            string Domain(string value) => p.Transfer.RejectOutsideDomain
                ? $"all({value} >= {Number((float)p.Transfer.DomainMinimum)}) && all({value} <= {Number((float)p.Transfer.DomainMaximum)})" : "true";
            b.AppendLine($"bool {prefix}_decode_valid(float3 rgb) {{ return all(isfinite(rgb)) && ({Domain("rgb")}); }}");
            if (stableRgb && p.Transfer.RejectOutsideDomain)
            {
                b.AppendLine($"float {prefix}_decode_component(float x){{if(!isfinite(x)||x<{Number((float)p.Transfer.DomainMinimum)}||x>{Number((float)p.Transfer.DomainMaximum)})return asfloat(0x7fc00000u);return cm_scalar_{suffix}_decode(x);}}");
            }

            b.AppendLine($"float3 {prefix}_decode(float3 rgb) {{");
            if (!stableRgb)
            {
                b.AppendLine($"if (!{prefix}_decode_valid(rgb)) return {prefix}_invalid();");
            }

            var decodeFunction = stableRgb && p.Transfer.RejectOutsideDomain ? prefix + "_decode_component" : "cm_scalar_" + suffix + "_decode";
            string Decode(string component) => $"{decodeFunction}({component})";
            b.AppendLine($"precise float3 scene = float3({Decode("rgb.r")},{Decode("rgb.g")},{Decode("rgb.b")});");
            if (p.Transfer.Hlg is { } hlg)
            {
                b.AppendLine($"precise float3 cm_linear = {prefix}_hlg_ootf(scene,{u?.HlgPeak ?? Number(hlg.PeakNits)},{u?.HlgGamma ?? Number(hlg.SystemGamma)});");
            }
            else
            {
                b.AppendLine($"precise float3 cm_linear = scene * {u?.Scale ?? Number(p.ScaleTo100Nits)};");
            }

            b.AppendLine($"return mul({u?.ToCanonical ?? Matrix(p.RgbToCanonical.Values)},cm_linear); }}");
            if (curve.HasInverse)
            {
                // 出力側で RGB 原色への変換と HLG シーン値の範囲を解決済みの場合がある。
                // その成分を直接符号化し、行列と逆 OOTF を重ねて適用しない。
                b.AppendLine($"float3 {prefix}_encode_scene(float3 scene) {{ return float3(cm_scalar_{suffix}_encode(scene.r),cm_scalar_{suffix}_encode(scene.g),cm_scalar_{suffix}_encode(scene.b)); }}");
                b.AppendLine($"bool {prefix}_encode_valid(float3 canonical) {{ return all(isfinite(canonical)); }}");
                b.AppendLine($"float3 {prefix}_encode(float3 canonical) {{");
                if (!stableRgb)
                {
                    b.AppendLine($"if (!{prefix}_encode_valid(canonical)) return {prefix}_invalid();");
                }

                b.AppendLine($"precise float3 cm_linear = mul({u?.FromCanonical ?? Matrix(p.CanonicalToRgb.Values)},canonical); precise float3 scene;");
                if (p.Transfer.Hlg is { } inverseHlg)
                {
                    b.AppendLine($"scene = {prefix}_hlg_inverse_ootf(cm_linear,{u?.HlgPeak ?? Number(inverseHlg.PeakNits)},{u?.HlgGamma ?? Number(inverseHlg.SystemGamma)});");
                }
                else
                {
                    b.AppendLine($"scene = cm_linear / {u?.Scale ?? Number(p.ScaleTo100Nits)};");
                }

                b.AppendLine($"precise float3 encoded = float3(cm_scalar_{suffix}_encode(scene.r),cm_scalar_{suffix}_encode(scene.g),cm_scalar_{suffix}_encode(scene.b));");
                if (stableRgb && p.Transfer.RejectOutsideDomain)
                {
                    foreach (var channel in new[] { "r", "g", "b" })
                    {
                        b.AppendLine($"if(!isfinite(encoded.{channel})||encoded.{channel}<{Number((float)p.Transfer.DomainMinimum)}||encoded.{channel}>{Number((float)p.Transfer.DomainMaximum)})encoded.{channel}=asfloat(0x7fc00000u);");
                    }
                }

                b.AppendLine(stableRgb ? "return encoded; }" : $"if (!({Domain("encoded")})) return {prefix}_invalid(); return encoded; }}");
            }
            return b.ToString();
        }
        private static string Matrix(IReadOnlyList<float> matrix) => "float3x3(" + string.Join(',', matrix.Select(Number)) + ")";
        private static string Number(float number)
        {
            var text = number.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? text : text + ".0";
        }
    }
}
