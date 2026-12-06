using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Globalization;
using System.Text;

using YMM4ColorManagementPlugin.PluginApi;
namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class ScalarEncodingHlsl
    {
        internal sealed record Uniforms(string ToCanonical, string FromCanonical, string Scale, string HlgPeak, string HlgGamma, string HlgWeights,
            ScalarNode? Decode = null, ScalarNode? Encode = null, IReadOnlyDictionary<string, string>? Symbols = null);
        internal static string Generate(string symbol, ColorEncodingPlan p, bool stableRgb = false, bool previewWorkingDecode = false)
            => GenerateCore(symbol, p, stableRgb, null, previewWorkingDecode);
        internal static string GenerateUniform(string identity, ColorEncodingPlan p, Uniforms uniforms) => GenerateCore(identity[..48], p, true, uniforms);
        private static string GenerateCore(string symbol, ColorEncodingPlan p, bool stableRgb, Uniforms? u, bool previewWorkingDecode = false)
        {
            var suffix = "v_" + symbol;
            var prefix = "cm_" + symbol;
            var b = new StringBuilder(u?.Decode is { } decode ? ScalarAstHlsl.GenerateSymbolic(decode, suffix + "_decode", u.Symbols!) : ScalarAstHlsl.Generate(p.Transfer.Red.DecodeAst!, suffix + "_decode", stableRgb));
            if (p.Transfer.Red.EncodeAst is { } encoder)
            {
                b.AppendLine(u?.Encode is { } encode ? ScalarAstHlsl.GenerateSymbolic(encode, suffix + "_encode", u.Symbols!) : ScalarAstHlsl.Generate(encoder, suffix + "_encode"));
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

            if (previewWorkingDecode)
            {
                b.AppendLine("bool Ymm4PreviewIsNaN(float x) { return (asuint(x) & 0x7fffffffu) > 0x7f800000u; }");
            }

            b.AppendLine($"float3 {prefix}_decode(float3 rgb) {{");
            if (!stableRgb)
            {
                b.AppendLine($"if (!{prefix}_decode_valid(rgb)) return {prefix}_invalid();");
            }

            var decodeFunction = stableRgb && p.Transfer.RejectOutsideDomain ? prefix + "_decode_component" : "cm_scalar_" + suffix + "_decode";
            // 入力の寄与から除くのは NaN だけ。符号化値の 0 は
            // 定義域外の可能性や、復号して 0 以外になる可能性がある。
            string Decode(string component) => previewWorkingDecode
                ? $"Ymm4PreviewIsNaN({component}) ? 0.0 : {decodeFunction}({component})"
                : $"{decodeFunction}({component})";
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
            if (p.Transfer.Red.EncodeAst is not null)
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
