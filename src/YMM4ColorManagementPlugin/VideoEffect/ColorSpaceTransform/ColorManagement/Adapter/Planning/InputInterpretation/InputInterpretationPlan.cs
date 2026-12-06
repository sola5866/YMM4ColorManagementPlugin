// 受け取った画素の意味を選択色へつなぐために、必要な符号化・復号の数値計画と処理上の色の意味を保持する。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Planning.InputInterpretation
{
    internal readonly record struct InputInterpretationPlan(ColorEncodingPlan? EncodeCurrent, ColorEncodingPlan? DecodeSelected,
            ManagedEffectContentState Content, ManagedInputInterpretation Interpretation,
            ManagedEffectProcessingSemantics? EncodeSemantics, ManagedEffectProcessingSemantics? DecodeSemantics,
            ResolvedRgbEncodingPlan? PreparedEncode, ResolvedRgbEncodingPlan? PreparedDecode);
}
