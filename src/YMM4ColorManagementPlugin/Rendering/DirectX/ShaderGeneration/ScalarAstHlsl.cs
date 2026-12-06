using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Globalization;
using System.Text;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class ScalarAstHlsl
    {
        private static readonly Lazy<ScalarAstNode> pqDecode = new(() =>
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            return ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog), catalog.GetDocument("bt2020-d65-pq").Reference(DefinitionScope.Catalog), requireInverse: false).Transfer.Red.DecodeAst!;
        });
        private static bool Same(ScalarAstNode a, ScalarAstNode b) => a.Op == b.Op && a.Boolean == b.Boolean
            && BitConverter.DoubleToInt64Bits(a.Number) == BitConverter.DoubleToInt64Bits(b.Number)
            && a.Children.Count == b.Children.Count && a.Children.Zip(b.Children).All(pair => Same(pair.First, pair.Second));
        private sealed record Node(string Op, bool Boolean, double Number, IReadOnlyList<Node> Children, string? Parameter = null);
        private static Node Project(ScalarAstNode n) => new(n.Op, n.Boolean, n.Number, n.Children.Select(Project).ToArray());
        private static Node Project(ScalarNode n) => new(n.Op, n.Boolean, n.Number, n.Children.Select(Project).ToArray(), n.ParameterName);
        /// <summary>cm_scalar_{suffix} という関数を返します。条件式の分岐は選ばれた側だけを評価します。</summary>
        internal static string Generate(ScalarAstNode root, string suffix, bool stableRgb = false)
            => Emit(Project(root), suffix, stableRgb && Same(root, pqDecode.Value), null);
        // 使用できるシンボルは生成時に宣言されたパラメーターだけ。決められた一様変数に対応付ける。
        internal static string GenerateSymbolic(ScalarNode root, string suffix, IReadOnlyDictionary<string, string> uniforms)
        {
            if (uniforms.Any(p => !IsIdentifier(p.Key) || !IsIdentifier(p.Value)))
            {
                throw new ArgumentException("color-expression-uniform-name");
            }

            return Emit(Project(root), suffix, false, uniforms);
        }
        private static string Emit(Node root, string suffix, bool stablePq, IReadOnlyDictionary<string, string>? uniforms)
        {
            if (!IsIdentifier(suffix) || suffix.Length > 64)
            {
                throw new ArgumentException("color-expression-function-name", nameof(suffix));
            }

            var text = new StringBuilder();
            text.AppendLine($"float cm_scalar_{suffix}(float x) {{");
            if (stablePq)
            {
                // 構文木が完全に一致する場合だけ適用する。カスタム曲線と Legacy16 は元の式を維持する。
                // expm1 を使い、1 に近い x^(1/m2) が減算前に丸められることを避ける。
                // |r| が 1/8 以下なら、省略した第 7 項の絶対値は 1e-10 未満。
                // 正規化された float では範囲縮小が厳密に行える。
                // |z| が 0.172 以下では対数の奇数次級数を使い、隣接するコード間でのアダプター固有の組み込み関数誤差を避ける。
                text.AppendLine("""
precise float cm_ax=abs(x);
[branch] if(cm_ax>=0.0001 && cm_ax<=1.0) {


    uint cm_bits=asuint(x)&0x7fffffffu;
    int cm_e=int((cm_bits>>23u)&255u)-127;
    precise float cm_m=asfloat((cm_bits&0x007fffffu)|0x3f800000u);
    if(cm_m>1.4142135623730951) {cm_m*=0.5;cm_e++;}
    precise float cm_z=(cm_m-1.0)/(cm_m+1.0);
    precise float cm_z2=cm_z*cm_z;
    precise float cm_log=2.0*cm_z*(1.0+cm_z2*(1.0/3.0+cm_z2*(1.0/5.0+cm_z2*(1.0/7.0+cm_z2*(1.0/9.0+cm_z2/11.0)))))+cm_e*0.6931471805599453;
    precise float cm_r=cm_log*(32.0/2523.0);
    precise float cm_u=cm_r*(1.0+cm_r*(0.5+cm_r*(1.0/6.0+cm_r*(1.0/24.0+cm_r*(1.0/120.0+cm_r/720.0)))));
    precise float cm_q=max(0.0,0.1640625+cm_u)/(0.1640625-18.6875*cm_u);
    precise float cm_q2=cm_q*cm_q;
    precise float cm_q6=(cm_q2*cm_q2)*cm_q2;
    return sign(x)*10000.0*cm_q6*pow(cm_q,362.0/1305.0);
}
""");
            }
            var sequence = 0;
            string Visit(Node node)
            {
                if (node.Op == "constant")
                {
                    return Number(node.Number);
                }

                if (node.Op == "x")
                {
                    return "x";
                }

                if (node.Op == "parameter")
                {
                    return node.Parameter is { } name && uniforms is not null && uniforms.TryGetValue(name, out var symbol) ? symbol : throw new ArgumentException("color-expression-unbound-uniform");
                }

                if (node.Op == "?:")
                {
                    var condition = Visit(node.Children[0]);
                    var name = "cm_v" + sequence++;
                    text.AppendLine($"precise float {name}; [branch] if ({condition}) {{");
                    var yes = Visit(node.Children[1]);
                    text.AppendLine($"{name} = {yes}; }} else {{");
                    var no = Visit(node.Children[2]);
                    text.AppendLine($"{name} = {no}; }}");
                    return name;
                }
                var children = node.Children.Select(Visit).ToArray();
                var expression = node.Op == "neg" ? $"(-{children[0]})"
                    : node.Op is "+" or "-" or "*" or "/" or "<" or "<=" or ">" or ">=" or "==" or "!="
                        ? $"({children[0]} {node.Op} {children[1]})"
                        : $"{node.Op}({string.Join(", ", children)})";
                var temporary = "cm_v" + sequence++;
                text.AppendLine($"{(node.Boolean ? "bool" : "precise float")} {temporary} = {expression};");
                return temporary;
            }
            text.AppendLine("return " + Visit(root) + ";");
            text.AppendLine("}");
            return text.ToString();
        }

        private static bool IsIdentifier(string text) => !string.IsNullOrEmpty(text)
            && (char.IsAsciiLetter(text[0]) || text[0] == '_') && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
        private static string Number(double value)
        {
            var text = value.ToString("R", CultureInfo.InvariantCulture);
            return text.Contains('.') || text.Contains('E') ? text : text + ".0";
        }
    }

}
