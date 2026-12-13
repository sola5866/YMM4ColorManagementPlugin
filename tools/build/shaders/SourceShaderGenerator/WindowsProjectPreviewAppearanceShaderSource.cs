using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.SourceShaderGenerator
{
    // シーン白のスケールを適用し、設定に応じて作業 RGB を BT.709 原色に変換する。アルファは維持する。
    internal static class WindowsProjectPreviewAppearanceShaderSource
    {
        internal static readonly string Source = Create();
        private static string Create()
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var definition = catalog.GetDocument("bt709-d65-linear");
            var program = GpuEncodingProgram.GenerateRgbDecode(ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog),
                definition.Reference(DefinitionScope.Catalog), new(sdrWhiteNits: 100), requireInverse: true));
            return program.HlslSource + $$"""
Texture2D InputTexture : register(t0);
SamplerState InputSampler : register(s0);
cbuffer Constants : register(b0) { float ApplyTransform; float OutputGamut; float SceneWhiteScale; float Padding; };
float3 Bt2020ToBt709(float3 v) { return {{program.FunctionPrefix}}_encode(v); }
float4 main(float4 p:SV_POSITION,float4 s:SCENE_POSITION,float4 uv:TEXCOORD0):SV_Target {
    float4 c=InputTexture.Sample(InputSampler,uv.xy);if(ApplyTransform<0.5)return c;
    float3 rgb=c.rgb/(SceneWhiteScale>0?SceneWhiteScale:1);
    return float4(OutputGamut<0.5?Bt2020ToBt709(rgb):rgb,c.a);
}
""";
        }
    }
}
