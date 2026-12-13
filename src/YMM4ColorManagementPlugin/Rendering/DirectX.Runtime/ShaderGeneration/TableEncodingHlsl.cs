using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Globalization;
using System.Text;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class TableEncodingHlsl
    {
        internal static string Generate(string symbol, CurveTableData table, float minimum, float maximum,
            float scale, float[] forward, float[] inverse, bool hasInverse, bool rawRgb = false)
        {
            var p = "cm_" + symbol;
            var b = new StringBuilder();
            var width = Number(maximum - minimum);
            b.AppendLine($"Texture2D<float4> {p}_table;");
            b.AppendLine($"float3 {p}_invalid() {{ return asfloat(uint3(0x7fc00000u,0x7fc00000u,0x7fc00000u)); }}");
            for (var c = 0; c < 3; c++)
            {
                var values = table.Channels[c];
                var last = values.Count - 1;
                var name = p + "_c" + c;
                WriteDecodeChannel(b, p, c, values, minimum, maximum);
                if (!hasInverse)
                {
                    continue;
                }

                b.AppendLine($"float {name}_encode(float x) {{");
                b.AppendLine($"if(!isfinite(x)||x<{Number(values[0])}||x>{Number(values[last])})return asfloat(0x7fc00000u);");
                b.AppendLine($"[branch] if (x == {Number(values[0])}) return {Number(minimum)};");
                b.AppendLine($"[branch] if (x == {Number(values[last])}) return {Number(maximum)};");
                b.AppendLine($"uint lo = 0u; uint hi = {last}u;");
                // コンパイラーが生成する探索回数に上限のある二分探索。利用者が指定する式ではループを使えない。
                b.AppendLine($"[unroll] for (uint step=0u; step<16u; ++step) {{ [branch] if (hi-lo>1u) {{ uint mid=lo+(hi-lo)/2u; [branch] if ({name}_at(mid)<=x) lo=mid; else hi=mid; }} }}");
                b.AppendLine($"precise float a={name}_at(lo); precise float z={name}_at(hi); precise float pos=((float)lo+(x-a)/(z-a))/{last}.0;");
                b.AppendLine($"return {Number(minimum)} + {width}*pos; }}");
            }
            b.AppendLine($"bool {p}_decode_valid(float3 rgb) {{ return all(isfinite(rgb)) && all(rgb>={Number(minimum)}) && all(rgb<={Number(maximum)}); }}");
            b.AppendLine($"float3 {p}_decode(float3 rgb) {{ {(rawRgb ? "" : $"if (!{p}_decode_valid(rgb)) return {p}_invalid();")} precise float3 v=float3({p}_c0_decode(rgb.r),{p}_c1_decode(rgb.g),{p}_c2_decode(rgb.b))*{Number(scale)}; return mul({Matrix(forward)},v); }}");
            if (hasInverse)
            {
                b.AppendLine($"bool {p}_encode_valid(float3 canonical) {{ precise float3 v=mul({Matrix(inverse)},canonical)/{Number(scale)}; return all(isfinite(v)) && all(v>=float3({string.Join(',', table.Channels.Select(c => Number(c[0])))})) && all(v<=float3({string.Join(',', table.Channels.Select(c => Number(c[^1])))})); }}");
                b.AppendLine($"float3 {p}_encode(float3 canonical) {{ {(rawRgb ? "" : $"if (!{p}_encode_valid(canonical)) return {p}_invalid();")} precise float3 v=mul({Matrix(inverse)},canonical)/{Number(scale)}; return float3({p}_c0_encode(v.r),{p}_c1_encode(v.g),{p}_c2_encode(v.b)); }}");
            }
            return b.ToString();
        }
        internal static void WriteDecodeChannel(StringBuilder b, string prefix, int channel, IReadOnlyList<float> values, float minimum, float maximum)
        {
            var last = values.Count - 1;
            var name = prefix + "_c" + channel;
            b.AppendLine($"float {name}_at(uint i) {{ return {prefix}_table.Load(int3(i % 256u,i / 256u,0))[{channel}]; }}");
            b.AppendLine($"float {name}_decode(float x) {{");
            b.AppendLine($"if(!isfinite(x)||x<{Number(minimum)}||x>{Number(maximum)})return asfloat(0x7fc00000u);");
            b.AppendLine($"[branch] if (x == {Number(minimum)}) return {Number(values[0])};");
            b.AppendLine($"[branch] if (x == {Number(maximum)}) return {Number(values[last])};");
            b.AppendLine($"precise float pos = ((x - {Number(minimum)}) / {Number(maximum - minimum)}) * {last}.0;");
            b.AppendLine($"if(!isfinite(pos)||pos<0.0||pos>{last}.0)return asfloat(0x7fc00000u);");
            // 先に上端を処理し、floor・uint 変換・Load の前に残りの入力範囲を検証する。
            b.AppendLine($"uint i = min((uint)floor(pos),{last - 1}u); precise float a = {name}_at(i); precise float z = {name}_at(i+1u);");
            b.AppendLine("return a + (z-a)*(pos-(float)i); }");
        }
        private static string Matrix(float[] values) => "float3x3(" + string.Join(',', values.Select(Number)) + ")";
        private static string Number(float value)
        {
            var s = value.ToString("R", CultureInfo.InvariantCulture);
            return s.Contains('.') || s.Contains('E') ? s : s + ".0";
        }
    }
}
