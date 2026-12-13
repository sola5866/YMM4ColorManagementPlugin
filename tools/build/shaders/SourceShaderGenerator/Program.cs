using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput;
using YMM4ColorManagementPlugin.ShaderBuild;

namespace YMM4ColorManagementPlugin.SourceShaderGenerator
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            // バイトコードを生成する工程は、成果物の種類と出力先を渡す。
            if (args is ["cst", var cstDirectory])
            {
                SharedColorPresetCatalog.ValidateBuiltIn();
                CstShaderGeneration.Write(cstDirectory);
                return;
            }

            if (args is ["preview", var previewDirectory])
            {
                PreviewShaderGeneration.Write(previewDirectory);
                return;
            }

            if (args is ["background", var backgroundDirectory])
            {
                Directory.CreateDirectory(backgroundDirectory);
                ShaderBytecodeOutput.Compile(Path.Combine(backgroundDirectory, "TimelineBackground.cso"),
                    TimelineBackgroundShaderSource.Create(), "TimelineBackgroundShader.hlsl", "main", "ps_5_0");
                return;
            }

            if (args is ["decoded-video", var shaderDirectory, var output])
            {
                DecodedVideoShaderGeneration.Write(Path.GetFullPath(shaderDirectory), Path.GetFullPath(output));
                return;
            }

            WriteVideoShaders(Path.GetFullPath(args[0]));
        }

        private static void WriteVideoShaders(string directory)
        {
            Directory.CreateDirectory(directory);
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var view = new ColorDefinitionView(catalog);
            var srgb = CreateDecodeProgram("bt709-d65-srgb");
            var matrix = "float3x3(" + string.Join(',', srgb.Plan.CanonicalToRgb.Values.Select(Number)) + ")";
            var records = new List<object>();
            string[] encodingIds =
            [
                "bt709-d65-srgb", "bt709-d65-gamma-2.4", "bt2020-d65-gamma-2.4",
                "bt709-d65-pq", "bt2020-d65-pq", "bt709-d65-hlg", "bt2020-d65-hlg",
                "smpte170m-d65-gamma-2.4", "bt470bg-d65-gamma-2.4",
            ];

            foreach (var id in encodingIds)
            {
                var input = CreateDecodeProgram(id);
                // sRGB 入力では出力側も同じ関数を使うため、定義は一度だけ出力する。
                var functions = input.FunctionPrefix == srgb.FunctionPrefix
                    ? input.HlslSource
                    : input.HlslSource + "\n" + srgb.HlslSource;
                // ストレート RGB を線形 BT.2020 経由で sRGB に変換し、出力にアルファを掛け直す。
                var source = functions + $$"""

                    Texture2D<float4> Input:register(t0);
                    RWTexture2D<float4> Output:register(u0);
                    RWTexture2D<uint> Validation:register(u1);
                    [numthreads(8,8,1)]void Ymm4EncodingMain(uint3 id:SV_DispatchThreadID)
                    {
                        uint w,h;Output.GetDimensions(w,h);if(id.x>=w||id.y>=h)return;
                        float4 p=Input.Load(int3(id.xy,0));
                        if(!all(isfinite(p))||p.a<0||p.a>1||(p.a==0&&any(p.rgb!=0))){uint previous;InterlockedOr(Validation[uint2(0,0)],1u,previous);Output[id.xy]=0;return;}
                        if(p.a==0){Output[id.xy]=0;return;}
                        precise float3 linear2020={{input.FunctionPrefix}}_decode(p.rgb/p.a);
                        precise float3 linear709=mul({{matrix}},linear2020);
                        precise float3 encoded={{srgb.FunctionPrefix}}_encode_scene(saturate(linear709))*p.a;
                        if(!all(isfinite(encoded))){uint previous;InterlockedOr(Validation[uint2(0,0)],16u,previous);Output[id.xy]=0;return;}
                        Output[id.xy]=float4(encoded,p.a);
                    }
                    """;

                var bytes = Encoding.UTF8.GetBytes(source);
                File.WriteAllBytes(Path.Combine(directory, id + ".hlsl"), bytes);
                ShaderBytecodeOutput.Compile(Path.Combine(directory, id + ".cso"), source,
                    "StandaloneVideo.hlsl", "Ymm4EncodingMain", "cs_5_0");
                records.Add(new
                {
                    id,
                    inputPlan = input.PlanIdentity,
                    srgbPlan = srgb.PlanIdentity,
                    sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                });
            }

            ShaderBytecodeOutput.Compile(Path.Combine(directory, "QuantizeVideoRgb.cso"),
                StandardVideoQuantizationShaderSource.Source, "QuantizeVideoRgb.hlsl", "Quantize", "cs_5_0");
            File.WriteAllText(Path.Combine(directory, "manifest.json"),
                JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Compiled {records.Count} standalone video conversion shaders and the quantization shader.");

            GpuEncodingProgram CreateDecodeProgram(string id)
            {
                var parameters = id.EndsWith("-hlg", StringComparison.Ordinal)
                    ? new EncodingParameters(sdrWhiteNits: 100, hlgPeakNits: 1000, hlgSystemGamma: 1.2)
                    : new EncodingParameters(sdrWhiteNits: 100);
                var reference = catalog.GetDocument(id).Reference(DefinitionScope.Catalog);
                return GpuEncodingProgram.GenerateArtifactRgbDecode(
                    ColorEncodingCompiler.Compile(view, reference, parameters, requireInverse: false));
            }
        }

        private static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);
    }
}
