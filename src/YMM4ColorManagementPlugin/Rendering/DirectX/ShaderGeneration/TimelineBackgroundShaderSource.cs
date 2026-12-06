using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class TimelineBackgroundShaderSource
    {
        internal static string Create()
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var view = new ColorDefinitionView(catalog);
            var programs = new[] { "bt709-d65-srgb", "bt709-d65-bt709", "bt2020-d65-bt709", "bt2020-d65-pq", "bt2020-d65-hlg" }
                .Select((id, slot) => GpuEncodingProgram.GenerateBackground(ColorEncodingCompiler.Compile(view, catalog.GetDocument(id).Reference(DefinitionScope.Catalog),
                    new(sdrWhiteNits: 100, hlgPeakNits: id.EndsWith("-hlg", StringComparison.Ordinal) ? 1000 : null,
                        hlgSystemGamma: id.EndsWith("-hlg", StringComparison.Ordinal) ? 1.2 : null), requireInverse: false), slot)).ToArray();
            // タイムライン背景の HLG には、ピーク 1,000 nit、ガンマ 1.2 の基準条件を使う。
            var source = string.Join("\n", programs.Select(p => p.HlslSource)) + $$"""
cbuffer Constants : register(b0) { float4 Color; float4 Parameters; };
float4 main(float4 pos : SV_POSITION, float4 scene : SCENE_POSITION) : SV_Target
{
    if (Color.a == 0) return 0;
    if (Parameters.y < 0) return Color;
    float3 canonicalRgb = Parameters.y < 0.5 ? {{programs[0].FunctionPrefix}}_decode(Color.rgb)
        : (Parameters.y < 1.5 ? {{programs[1].FunctionPrefix}}_decode(Color.rgb)
                             : (Parameters.y < 2.5 ? {{programs[2].FunctionPrefix}}_decode(Color.rgb)
        : (Parameters.y < 3.5 ? {{programs[3].FunctionPrefix}}_decode(Color.rgb)
                             : {{programs[4].FunctionPrefix}}_decode(Color.rgb))));
    return float4(canonicalRgb * Parameters.x * Color.a, Color.a);
}
""";
            return source;
        }
    }

}
