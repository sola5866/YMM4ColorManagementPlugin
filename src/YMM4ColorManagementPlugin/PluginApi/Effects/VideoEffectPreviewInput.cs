using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.Effects
{
    /// <summary>エフェクトが受け取った入力の CPU メタデータです。GPU 上の画素へのアクセス権限は含みません。</summary>
    internal sealed record VideoEffectPreviewInput(EffectColorState ColorState, ProjectColorContext Project,
        IColorDefinitionView Definitions, ColorEncoding PixelEncoding, PixelEncoding Pixels, RgbColorSemantics PixelSemantics)
    {
        internal IccRgbProfile? IccProfile { get; init; }
    }
}
