using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // プレビューへの受け渡し前に、共有の符号付き sRGB で RGB を符号化する。
    internal static class PreviewSrgbEncodingShaderSource
    {
        public static readonly string Source = CreateSource();

        private static string CreateSource()
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var definition = catalog.GetDocument("bt709-d65-srgb");
            var program = GpuEncodingProgram.GenerateRgbDecode(ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog),
                definition.Reference(DefinitionScope.Catalog), new(sdrWhiteNits: 100), requireInverse: true));
            // 符号付きの共通 sRGB で符号化し、精度の縮小は実際の出力形式に合わせる。
            return program.HlslSource + $$"""
Texture2D InputTexture : register(t0);
SamplerState InputSampler : register(s0);
cbuffer Constants : register(b0) { float ApplyTransform; float SceneWhiteScale; float Padding1; float Padding2; };

float4 main(float4 pos : SV_POSITION, float4 posScene : SCENE_POSITION, float4 uv0 : TEXCOORD0) : SV_Target
{
    float4 c = InputTexture.Sample(InputSampler, uv0.xy);
    if (ApplyTransform < 0.5) return c;
    if(all(c==0.0))return c;
    float a=c.a;
    float3 scene2020 = c.rgb / a;

    float3 encoded = {{program.FunctionPrefix}}_encode(scene2020 / max(SceneWhiteScale, 0.00000001));
    return float4(encoded * a, a);
}
""";
        }
    }
}
