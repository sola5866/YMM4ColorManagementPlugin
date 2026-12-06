using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Compilation.Scalar;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;

namespace YMM4ColorManagementPlugin.SourceShaderGenerator
{
    internal static class CstShaderGeneration
    {
        // 単体 CST が使う HLSL、バイトコード、色変換係数を同じ定義から生成する。
        internal static void Write(string output)
        {
            Directory.CreateDirectory(output);
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var view = new ColorDefinitionView(catalog);
            ColorEncodingPlan Plan(string gamut, string transfer) => ColorEncodingCompiler.Compile(view, SharedColorPresetCatalog.ResolveEncoding(gamut, transfer), transfer == "hlg" ? new EncodingParameters(100, hlgPeakNits: 1000, hlgSystemGamma: 1.2) : new EncodingParameters(100), true);
            var source = new StringBuilder(Header).AppendLine();
            var functions = new Dictionary<(string, string), string>();
            foreach (var side in new[] { "Input", "Output" })
            {
                foreach (var transfer in CstColorDefinitions.Transfers)
                {
                    var plan = Plan("bt2020-d65", transfer.Id);
                    var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("cst-uniform-v1/" + side + "/" + transfer.Id))).ToLowerInvariant();
                    var curve = (TransferDefinition)TypedColorDefinition.Read(catalog.Documents[transfer.Id]);
                    ScalarNode? decode = null, encode = null;
                    Dictionary<string, string>? symbols = null;
                    if (transfer.Id == "gamma")
                    {
                        var defaults = curve.Parameters.ToDictionary(p => p.Key, p => p.Value.Default);
                        var names = new HashSet<string> { "gamma" };
                        decode = ScalarExpression.ParseSymbolic(curve.Decode, defaults, names);
                        encode = ScalarExpression.ParseSymbolic(curve.Encode!, defaults, names);
                        symbols = new() { { "gamma", "Cst" + side + "Params.y" } };
                        // 式の出力は識別子だけを受け付けるため、定数バッファーの要素を HLSL の別名で参照する。
                        symbols["gamma"] = "Cst" + side + "Gamma";
                    }
                    var to = side == "Input" ? "float3x3(In0.xyz,In1.xyz,In2.xyz)" : "float3x3(Back0.xyz,Back1.xyz,Back2.xyz)";
                    var from = side == "Input" ? "float3x3(InBack0.xyz,InBack1.xyz,InBack2.xyz)" : "float3x3(Out0.xyz,Out1.xyz,Out2.xyz)";
                    source.AppendLine(ScalarEncodingHlsl.GenerateUniform(id, plan, new(to, from, "Cst" + side + "Params.x", "Cst" + side + "Params.z", "Cst" + side + "Params.w", "Cst" + side + "Luma.xyz", decode, encode, symbols)));
                    functions[(side, transfer.Id)] = "cm_" + id[..48];
                }
            }

            source.AppendLine(RgbMappingShaderSource.CreateUniform());
            foreach (var side in new[] { "Input", "Output" })
            {
                source.AppendLine("float3 Cst" + side + "(float3 v){ switch((int)CstSelection." + (side == "Input" ? "x" : "y") + "){");
                // 実行側が指定する番号に合わせて、伝達関数を定義表と同じ順で並べる。
                for (int i = 0; i < CstColorDefinitions.Transfers.Count; i++)
                {
                    var transfer = CstColorDefinitions.Transfers[i];
                    source.AppendLine("case " + i + ":return " + functions[(side, transfer.Id)] + (side == "Input" ? "_decode(v);" : "_encode(v);"));
                }
                source.AppendLine("default:return asfloat(uint3(0x7fc00000u,0x7fc00000u,0x7fc00000u));}}");
            }
            var linear = CstColorDefinitions.Transfers.Select((v, i) => (v, i)).Single(p => p.v.Id == "linear").i;
            source.AppendLine(Kernel.Replace("LINEAR_INDEX", linear.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
            var text = source.ToString();
            File.WriteAllText(Path.Combine(output, "cst.hlsl"), text, new UTF8Encoding(false));
            using (var compiled = Vortice.D3DCompiler.Compiler.Compile(text, "Ymm4EncodingMain", "CstUniform.hlsl", "cs_5_0"))
            {
                File.WriteAllBytes(Path.Combine(output, "cst.cso"), compiled.AsBytes());
            }

            var gamuts = CstColorDefinitions.Gamuts.Select(gamut =>
            {
                var linear = Plan(gamut.Id, "linear");
                // 原色行列は撮影色域にも必要。HLGの係数は許可した組にだけ用意する。
                var hlg = CstColorDefinitions.IsAllowed(gamut.Id, "hlg", input: true)
                    || CstColorDefinitions.IsAllowed(gamut.Id, "hlg", input: false)
                    ? Plan(gamut.Id, "hlg").Transfer.Hlg : null;
                return new
                {
                    id = gamut.Id,
                    toCanonical = linear.RgbToCanonical.Values,
                    fromCanonical = linear.CanonicalToRgb.Values,
                    luma = hlg is null ? null : new[] { hlg.RedLuma, hlg.GreenLuma, hlg.BlueLuma },
                };
            }).ToArray();
            var scenes = CstColorDefinitions.Transfers.Where(t => t.Role == CstTransferRole.Scene).Select(t => { var curve = (TransferDefinition)TypedColorDefinition.Read(catalog.Documents[t.Id]); return new { id = t.Id, white = SceneTransferReference.Coefficient(curve, t.ReferenceSignal!.Value), peak = SceneTransferReference.Coefficient(curve, 1) }; }).ToArray();
            File.WriteAllText(Path.Combine(output, "cst-coefficients.json"), JsonSerializer.Serialize(new
            {
                schema = "cst-uniform-v1",
                transfers = CstColorDefinitions.Transfers.Select(t => t.Id),
                gamuts,
                scenes,
                shaderSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Generated CST uniforms from the shared definitions, symbolic AST and mapping mathematics.");
        }
        private const string Header = """
    cbuffer Constants:register(b0){
     float4 In0,In1,In2,InBack0,InBack1,InBack2;
     float4 Out0,Out1,Out2,Back0,Back1,Back2;
     float4 CstInputParams,CstOutputParams,CstInputLuma,CstOutputLuma,CstSelection;
     float P,O,K,S,B,D,Mode,Reserved;
     float4 MatrixParts0,MatrixParts1,MatrixParts2,MatrixParts3,MatrixParts4,MatrixParts5,MatrixParts6,MatrixParts7,MatrixParts8;
     float4 ToneParts0,ToneParts1,ToneParts2,ToneParts3;
     float4 CstGamutValues,CstGamutWeights,CstLutValues;
    };
    #define CstInputGamma CstInputParams.y
    #define CstOutputGamma CstOutputParams.y
    #define CstToneEnabled CstSelection.z
    #define CstGamutMode CstSelection.w
    #define CstGamutStart CstGamutValues.x
    #define CstGamutPeak CstGamutValues.y
    """;
        private const string Kernel = """
    Texture2D<float4> CstInputTexture:register(t0);
    RWTexture2D<float4> CstOutputTexture:register(u0);
    RWTexture2D<uint> CstValidation:register(u1);
    float3 CstLinearPma(float3 v,float4 r0,float4 r1,float4 r2,float scale,bool decode){
     float2 r=SignedParts(v.r),g=SignedParts(v.g),b=SignedParts(v.b),s=Parts(scale);
     float2 x=Row(r0.xyz,r,g,b),y=Row(r1.xyz,r,g,b),z=Row(r2.xyz,r,g,b);
     return float3(Result(decode?Mul(x,s):Div(x,s)),Result(decode?Mul(y,s):Div(y,s)),Result(decode?Mul(z,s):Div(z,s)));
    }
    [numthreads(8,8,1)]void Ymm4EncodingMain(uint3 id:SV_DispatchThreadID){
     uint w,h;CstOutputTexture.GetDimensions(w,h);if(id.x>=w||id.y>=h)return;
     float4 p=CstInputTexture.Load(int3(id.xy,0));uint reason=0;
     if(!all(isfinite(p)))reason|=1u;if(p.a<0||p.a>1)reason|=2u;if(p.a==0&&any(p.rgb!=0))reason|=4u;
     if(reason!=0){uint previous;InterlockedOr(CstValidation[uint2(0,0)],reason,previous);CstOutputTexture[id.xy]=0;return;}
     if(p.a==0){CstOutputTexture[id.xy]=0;return;}
     precise float3 linearPma=(int)CstSelection.x==LINEAR_INDEX?CstLinearPma(p.rgb,In0,In1,In2,CstInputParams.x,true):CstInput(p.rgb/p.a)*p.a;
     if(!all(isfinite(linearPma))){uint previous;InterlockedOr(CstValidation[uint2(0,0)],16u,previous);CstOutputTexture[id.xy]=0;return;}
     precise float4 mapped=Ymm4RgbMap(float4(linearPma,p.a));
     if(!all(isfinite(mapped))){uint previous;InterlockedOr(CstValidation[uint2(0,0)],16u,previous);CstOutputTexture[id.xy]=0;return;}
     precise float3 encodedPma=(int)CstSelection.y==LINEAR_INDEX?CstLinearPma(mapped.rgb,Out0,Out1,Out2,CstOutputParams.x,false):CstOutput(mapped.rgb/p.a)*p.a;
     if(!all(isfinite(encodedPma))){uint previous;InterlockedOr(CstValidation[uint2(0,0)],16u,previous);CstOutputTexture[id.xy]=0;return;}
     CstOutputTexture[id.xy]=float4(encodedPma,p.a);
    }
    """;
    }
}
