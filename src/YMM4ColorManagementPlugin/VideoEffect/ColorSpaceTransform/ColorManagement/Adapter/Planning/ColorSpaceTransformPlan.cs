using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Planning
{
    // CST の設定方針と不変のメタデータを保持する。数値係数は ColorModel、ネイティブ資源は実行側が管理する。
    internal sealed record ColorSpaceTransformPlan(ColorEncodingPlan Canonical,
        ColorEncodingPlan? EncodeCurrent, ColorEncodingPlan? DecodeSelected,
        EffectColorState ColorState, MobiusToneMappingPlan? Tone, ColorEncodingPlan OutputProgram,
        ManagedEffectProcessingSemantics? EncodeSemantics = null, ManagedEffectProcessingSemantics? DecodeSemantics = null,
        ResolvedRgbEncodingPlan? PreparedEncode = null, ResolvedRgbEncodingPlan? PreparedDecode = null,
        GamutMappingPlan? Gamut = null, EffectColorTarget? InputTarget = null, CstToneLutPlan? Lut = null)
    {
        internal DirectXRgbMapping? Mapping
        {
            get; init;
        }
    }
}
