using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 既存の画素単位の数式を組み合わせる。CST が処理方針を選び、
    // 生成したソースは既存の上限付き符号化スロットが保持する。
    internal static class RgbMappingShaderSource
    {
        // CreateCore が受け取る変更不可の値。フレーム、解決器、コンテキスト、CST の方針は保持せず、
        // 現在の変換とメタデータは別の処理で検証する。
        internal sealed class PreparedMapping
        {
            private readonly MobiusToneMappingPlan? tone; private readonly GamutMappingPlan? gamut;
            private readonly float[] forward, back;
            internal string? Source
            {
                get;
            }
            internal PqIndexedRgbToneMapping? Lut
            {
                get;
            }
            internal PreparedMapping(MobiusToneMappingPlan? tone, GamutMappingPlan? gamut, ColorEncodingPlan output, PqIndexedRgbToneMapping? lut = null)
            {
                this.tone = tone;
                this.gamut = gamut;
                forward = output.CanonicalToRgb.Values.ToArray();
                back = output.RgbToCanonical.Values.ToArray();
                Lut = lut;
                Source = CreateCore(tone, gamut, output, false, lut);
            }
            internal bool Matches(MobiusToneMappingPlan? selectedTone, GamutMappingPlan? selectedGamut, ColorEncodingPlan output, PqIndexedRgbToneMapping? lut)
                => Lut == lut && SameTone(tone, selectedTone) && SameGamut(gamut, selectedGamut) && SameMatrix(forward, output.CanonicalToRgb.Values) && SameMatrix(back, output.RgbToCanonical.Values);
            private static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
            internal static bool SameTone(MobiusToneMappingPlan? a, MobiusToneMappingPlan? b) => ReferenceEquals(a, b) || a is not null && b is not null
                && a.Mode == b.Mode && Same(a.Peak, b.Peak) && Same(a.Output, b.Output) && Same(a.Knee, b.Knee) && Same(a.Scale, b.Scale) && Same(a.Coefficient, b.Coefficient) && Same(a.ChannelMix, b.ChannelMix);
            internal static bool SameGamut(GamutMappingPlan? a, GamutMappingPlan? b) => ReferenceEquals(a, b) || a is not null && b is not null
                && a.Mode == b.Mode && Same(a.Start, b.Start) && Same(a.Peak, b.Peak) && Same(a.Weights.X, b.Weights.X) && Same(a.Weights.Y, b.Weights.Y) && Same(a.Weights.Z, b.Weights.Z);
            private static bool SameMatrix(IReadOnlyList<float> a, IReadOnlyList<float> b)
            {
                if (a.Count != b.Count)
                {
                    return false;
                }

                for (var i = 0; i < a.Count; i++)
                {
                    if (!Same(a[i], b[i]))
                    {
                        return false;
                    }
                }

                return true;
            }
        }
        internal static string LinearPma(ColorEncodingPlan plan, ColorEncodingDirection direction, string prefix, out string operation,
            string? graphRows = null, string? graphScale = null)
        {
            var matrix = direction == ColorEncodingDirection.Decode ? plan.RgbToCanonical.Values : plan.CanonicalToRgb.Values;
            operation = "inputValue.rgb";
            if (graphRows is null && Identity(matrix) && plan.ScaleTo100Nits == 1)
            {
                return "";
            }

            var source = MobiusToneMappingShaderSource.Source;
            // 関数の宣言を境界にし、線形変換に必要な仮数・指数の演算だけを取り出す。
            var helpers = source[source.IndexOf("float2 Parts(", StringComparison.Ordinal)..source.IndexOf("float2 UniformParts(", StringComparison.Ordinal)]
                + source[source.IndexOf("float2 Normal(", StringComparison.Ordinal)..source.IndexOf("float2 PreparedRow(", StringComparison.Ordinal)];
            helpers = helpers.Replace("exponent+=(int)p.y;", "exponent+=(int)p.y;\nif(exponent>127)return asfloat(0x7f800000u);", StringComparison.Ordinal);
            // 同じ計画の間で変換する場合も、復号と符号化で関数の接頭辞を分ける。
            foreach (var name in new[] { "Parts", "Value", "SignedParts", "Normal", "Mul", "Div", "Add", "Sub", "Result", "SumLargestTermsFirst", "Row" })
            {
                helpers = System.Text.RegularExpressions.Regex.Replace(helpers, @"\b" + name + @"\b", prefix + "_" + name);
            }

            var result = new StringBuilder(helpers).AppendLine($"float3 {prefix}_pma(float3 v){{");
            var scale = graphScale ?? F(plan.ScaleTo100Nits);
            var rows = graphRows is null
                ? Enumerable.Range(0, 3).Select(row => $"float3({Row(matrix, row)})").ToArray()
                : Enumerable.Range(0, 3).Select(row => $"{graphRows}{row}.xyz").ToArray();
            var arithmetic = direction == ColorEncodingDirection.Decode ? "Mul" : "Div";
            if (graphRows is not null && Identity(matrix))
            {
                var nativeArithmetic = direction == ColorEncodingDirection.Decode ? "*" : "/";
                result.AppendLine($$"""
if ({{scale}}==1.0) return v;
if (!all(isfinite(v))) return v {{nativeArithmetic}} {{scale}};
float2 scale = {{prefix}}_Parts({{scale}});
return float3(
    {{prefix}}_Result({{prefix}}_{{arithmetic}}({{prefix}}_SignedParts(v.r), scale)),
    {{prefix}}_Result({{prefix}}_{{arithmetic}}({{prefix}}_SignedParts(v.g), scale)),
    {{prefix}}_Result({{prefix}}_{{arithmetic}}({{prefix}}_SignedParts(v.b), scale)));
}
""");
                operation = prefix + "_pma(inputValue.rgb)";
                return result.ToString();
            }

            var ordinary = $"mul(float3x3({string.Join(',', rows)}),v)" + (direction == ColorEncodingDirection.Decode ? "*" : "/") + scale;
            result.AppendLine($"if(!all(isfinite(v)))return {ordinary};");
            result.AppendLine($"float2 r={prefix}_SignedParts(v.r),g={prefix}_SignedParts(v.g),b={prefix}_SignedParts(v.b);");
            if (graphRows is not null)
            {
                result.AppendLine($$"""
float2 scale={{prefix}}_Parts({{scale}});
float3 result = 0.0;
float3x3 m = float3x3({{string.Join(',', rows)}});
// FXC should share the instructions for exponent arithmetic across the three channels.
[loop] for (int row=0; row<3; row++)
{
    float2 c = {{prefix}}_Row(m[row],r,g,b);
    float value = {{prefix}}_Result({{prefix}}_{{arithmetic}}(c,scale));
    if (row==0) result.r=value;
    else if (row==1) result.g=value;
    else result.b=value;
}
return result;
}
""");
                operation = prefix + "_pma(inputValue.rgb)";
                return result.ToString();
            }

            for (var row = 0; row < 3; row++)
            {
                result.AppendLine($"float2 c{row}={prefix}_Row({rows[row]},r,g,b);");
            }

            result.AppendLine($"return float3({string.Join(',', Enumerable.Range(0, 3).Select(i => $"{prefix}_Result({prefix}_{arithmetic}(c{i},{prefix}_Parts({scale})))"))});}}");
            operation = prefix + "_pma(inputValue.rgb)";
            return result.ToString();
        }
        internal static string? Create(MobiusToneMappingPlan? tone, GamutMappingPlan? gamut, ColorEncodingPlan output)
            => CreateCore(tone, gamut, output, false);
        internal static string? CreateForPublicConversion(RgbConversionPreparation plan, PqIndexedRgbToneMapping? lut)
            => CreateCore(plan.Tone, plan.Gamut, plan.Output, uniform: false, lut, plan.GamutMapsToBlack, enforceGamutBounds: true);
        internal static string? CreateForGraphConversion(RgbConversionPreparation plan, PqIndexedRgbToneMapping? lut)
            => CreateCore(plan.Tone, plan.Gamut, plan.Output, uniform: false, lut, plan.GamutMapsToBlack, enforceGamutBounds: true, graph: true);
        internal static string CreateUniform() => CreateCore(new(0, 0, 0, 1, 0, 0, 0), new(2, .8f, 0, new(1f / 3)), null, true)!;
        private static string? CreateCore(MobiusToneMappingPlan? tone, GamutMappingPlan? gamut, ColorEncodingPlan? output,
            bool uniform, PqIndexedRgbToneMapping? lut = null, bool gamutMapsToBlack = false, bool enforceGamutBounds = false, bool graph = false)
        {
            if (tone is null && gamut is null && lut is null && !gamutMapsToBlack)
            {
                return null;
            }

            var result = new StringBuilder();
            var forward = output?.CanonicalToRgb.Values ?? Array.Empty<float>();
            var back = output?.RgbToCanonical.Values ?? Array.Empty<float>();
            // アルファが小さくてストレート RGB の中間値を表せない場合も、
            // 仮数と指数の組により色域の演算をアルファ乗算済みの単位で行える。
            var mappingTone = tone ?? new MobiusToneMappingPlan(0, 0, 0, 1, 0, 0, 0);
            {
                result.AppendLine("#define PREPARED_UNIFORMS 0\n#define ZERO_CHANNEL_MIX 0\n#define MIXED_CHANNEL_MIX 0");
                if (!uniform)
                {
                    for (var row = 0; row < 3; row++)
                    {
                        result.AppendLine(graph ? $"#define Out{row} GraphTarget{row}" : $"static const float4 Out{row}=float4({Row(forward, row)},0);");
                        result.AppendLine(graph ? $"#define Back{row} GraphBack{row}" : $"static const float4 Back{row}=float4({Row(back, row)},0);");
                    }
                    if (graph)
                    {
                        result.AppendLine(FormattableString.Invariant($"""
#define P GraphTone0.x
#define O GraphTone0.y
#define K GraphTone0.z
#define S GraphTone0.w
#define B GraphTone1.x
#define D {(mappingTone.Mode == 3 ? "1.0" : "GraphTone1.y")}
#define Mode {mappingTone.Mode}
#define Reserved {(Identity(forward) && Identity(back) ? "3.0" : "GraphTone1.w")}
"""));
                    }
                    else
                    {
                        foreach (var pair in new[]{("P",mappingTone.Peak),("O",mappingTone.Output),("K",mappingTone.Knee),("S",mappingTone.Scale),("B",mappingTone.Coefficient),("D",mappingTone.ChannelMix),("Mode",(float)mappingTone.Mode),
                        ("Reserved",(float)((Identity(forward)?1:0)|(Identity(back)?2:0)))})
                        {
                            result.AppendLine($"static const float {pair.Item1}={F(pair.Item2)};");
                        }
                    }

                    for (var index = 0; index < 9; index++)
                    {
                        result.AppendLine($"static const float4 MatrixParts{index}=0;");
                    }

                    for (var index = 0; index < 4; index++)
                    {
                        result.AppendLine($"static const float4 ToneParts{index}=0;");
                    }
                }
                var source = MobiusToneMappingShaderSource.Source;
                // main の手前までが、トーンと色域のマッピングで使う補助関数群。
                var helpers = source[source.IndexOf("float2 Parts(", StringComparison.Ordinal)..source.IndexOf("float4 main(", StringComparison.Ordinal)];
                helpers = helpers.Replace("exponent+=(int)p.y;", "exponent+=(int)p.y;\nif(exponent>127)return asfloat(0x7f800000u);", StringComparison.Ordinal);
                var body = source[source.IndexOf("uint alphaBits", StringComparison.Ordinal)..source.LastIndexOf('}')];
                body = body.Replace(" || any(abs(c.rgb)>65504)", "", StringComparison.Ordinal);
                // 有限のアルファ乗算済み値では仮数と指数の組で計算する。
                // 例外的な入力では仮数と指数に分解せず、同じ選択済みの演算を通常の float で行う。
                result.Append(helpers).AppendLine("""
float Ymm4RgbToneChannel(float x){
    if(Mode==0)return x;
    if(Mode==1||Mode==3)return Mode==3?clamp(x,0,O):min(x,O);
    if(x>=P)return O;if(x<=K)return x;
    float h=x-K,c=O-K;return K+(h<c?h/(1+B*(h/c)):c/(c/h+B));
}
float4 Ymm4RgbToneExceptional(float4 c){
    if(Mode==0)return float4(c.rgb*S,c.a);
    float3 v=float3(dot(Out0.xyz,c.rgb/c.a),dot(Out1.xyz,c.rgb/c.a),dot(Out2.xyz,c.rgb/c.a))*S;
    float3 channels=float3(Ymm4RgbToneChannel(v.r),Ymm4RgbToneChannel(v.g),Ymm4RgbToneChannel(v.b));
    float m=max(v.r,max(v.g,v.b));float3 ratio=m>0?v*(Ymm4RgbToneChannel(m)/m):v;
    float3 mapped=lerp(ratio,channels,D)*c.a;
    return float4(dot(Back0.xyz,mapped),dot(Back1.xyz,mapped),dot(Back2.xyz,mapped),c.a);
}
""");
                body = body.Replace("))) return c;", "))) return Ymm4RgbToneExceptional(c);", StringComparison.Ordinal);
                result.Append("float4 Ymm4RgbTone(float4 c){").Append(body).AppendLine("}");
            }
            if (gamut is not null)
            {
                result.AppendLine(GamutMappingShaderSource.PointOperation);
                var peak = graph ? "GraphGamut0.z" : uniform ? "CstGamutPeak" : F(gamut.Peak);
                var start = graph ? "GraphGamut0.y" : uniform ? "CstGamutStart" : F(gamut.Start);
                var mode = uniform ? "CstGamutMode" : gamut.Mode.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var weights = graph ? "GraphGamut1.xyz" : uniform ? "CstGamutWeights.xyz" : $"float3({F(gamut.Weights.X)},{F(gamut.Weights.Y)},{F(gamut.Weights.Z)})";
                var clip = graph || uniform ? $"{peak}>0 && AtLeastParts(x,peak)?peak:x" : gamut.Peak > 0 ? "AtLeastParts(x,peak)?peak:x" : "x";
                var outside = enforceGamutBounds
                    ? "{float neutral=y.x<0?0:Result(peak);return float4(neutral,neutral,neutral,c.a);}"
                    : "return c;";
                result.AppendLine($$"""
                float2 GamutClip(float2 x,float2 peak){if(x.x<=0)return float2(0,0);return {{clip}};}
                float4 Ymm4RgbGamut(float4 c){
                    if(!all(isfinite(c)) || c.a<=0 || c.a>1){
                        if(all(c==0.0))return c;
                        float3 v=float3(dot(Out0.xyz,c.rgb/c.a),dot(Out1.xyz,c.rgb/c.a),dot(Out2.xyz,c.rgb/c.a));
                        float3 mapped=MapOutputGamut(v,{{weights}},{{start}},{{peak}},{{mode}})*c.a;
                        return float4(dot(Back0.xyz,mapped),dot(Back1.xyz,mapped),dot(Back2.xyz,mapped),c.a);
                    }
                    float2 r=SignedParts(c.r),g=SignedParts(c.g),b=SignedParts(c.b);
                    float2 x=Row(Out0.xyz,r,g,b),v=Row(Out1.xyz,r,g,b),z=Row(Out2.xyz,r,g,b);
                    float2 peak=Mul(Parts({{peak}}),Parts(c.a));
                    float2 mx=x,mv=v,mz=z;
                    if({{mode}}==1){mx=GamutClip(x,peak);mv=GamutClip(v,peak);mz=GamutClip(z,peak);}
                    else{
                        float2 y=Row({{weights}},x,v,z);
                        if(y.x<0 || ({{peak}}>0 && AtLeastParts(y,peak) && any(y!=peak))){{outside}}
                        if(y.x==0 || ({{peak}}>0 && all(y==peak))){mx=y;mv=y;mz=y;}
                        else{
                            float2 dx=Sub(x,y),dv=Sub(v,y),dz=Sub(z,y);
                            float2 distance=PositiveMax(Div(float2(-dx.x,dx.y),y),PositiveMax(Div(float2(-dv.x,dv.y),y),Div(float2(-dz.x,dz.y),y)));
                            if({{peak}}>0){float2 headroom=Sub(peak,y);distance=PositiveMax(distance,PositiveMax(Div(dx,headroom),PositiveMax(Div(dv,headroom),Div(dz,headroom))));}
                            if(!AtLeastParts(distance,Parts({{start}})) || distance.x==0)return c;
                            float radius=Result(distance),start={{start}};
                            float compressed=start+(1-start)*(1-exp(-(radius-start)/(1-start)));
                            float2 gain=Div(Parts(compressed),distance);
                            mx=Add(y,Mul(dx,gain));mv=Add(y,Mul(dv,gain));mz=Add(y,Mul(dz,gain));
                        }
                    }
                    if(all(mx==x)&&all(mv==v)&&all(mz==z))return c;
                    return float4(Result(Row(Back0.xyz,mx,mv,mz)),Result(Row(Back1.xyz,mx,mv,mz)),Result(Row(Back2.xyz,mx,mv,mz)),c.a);
                }
                """);
            }
            if (uniform || lut is not null)
            {
                if (graph)
                {
                    // D2D のリソーステクスチャのサンプラーはテクスチャと同じスロットに置く。
                    result.AppendLine(PqIndexedRgbToneLutShader.Source
                        .Replace("register(s0)", "register(s2)", StringComparison.Ordinal)
                        .Replace("uint width, height, depth;", "float width=GraphLutValues.z;", StringComparison.Ordinal)
                        .Replace("CstToneLutTexture.GetDimensions(width, height, depth);", "", StringComparison.Ordinal));
                }
                else
                {
                    result.AppendLine(PqIndexedRgbToneLutShader.Source);
                }
            }

            result.Append("float4 Ymm4RgbMap(float4 c){");
            if (tone is not null)
            {
                result.Append(uniform ? "if(CstToneEnabled>0.5)c=Ymm4RgbTone(c);" : "c=Ymm4RgbTone(c);");
            }

            if (uniform)
            {
                result.Append("if(CstLutValues.x>0)c=CstLutMap(c,CstLutValues.x,CstLutValues.y);");
            }
            else if (lut is not null)
            {
                result.Append(graph
                    ? "c=CstLutMap(c,GraphLutValues.x,GraphLutValues.y);"
                    : $"c=CstLutMap(c,{F(lut.Peak)},{F(lut.White)});");
            }

            if (gamut is not null)
            {
                result.Append(uniform ? "if(CstGamutMode>0.5)c=Ymm4RgbGamut(c);" : "c=Ymm4RgbGamut(c);");
            }

            return result.AppendLine(gamutMapsToBlack ? "return float4(0,0,0,c.a);}" : "return c;}").ToString();
        }
        private static string F(float value) => $"asfloat(0x{BitConverter.SingleToUInt32Bits(value):x8}u)";
        private static string Row(IReadOnlyList<float> matrix, int row) => string.Join(",", Enumerable.Range(row * 3, 3).Select(i => F(matrix[i])));
        internal static bool Identity(IReadOnlyList<float> matrix) => matrix.Count == 9 && Enumerable.Range(0, 9).All(i => BitConverter.SingleToUInt32Bits(matrix[i]) == (i % 4 == 0 ? 0x3f800000u : 0u));
    }
}
