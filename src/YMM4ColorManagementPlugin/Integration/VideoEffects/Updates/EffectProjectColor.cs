using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    internal static class EffectProjectColor
    {
        internal static ProjectColorContext Capture(ManagedEffectProjectColorContext? value)
        {
            if (value is not null && EffectProcessingProjection.GetFrameColorContext(value) is { } prepared)
            {
                return prepared;
            }

            if (value is not { ProcessingGeneration: > 0, Generation: > 0, WorkingEncoding: not null, WorkingSemantics: not null, WorkingDefinitions: not null }
                || string.IsNullOrWhiteSpace(value.OutputColorSpaceId))
            {
                throw new InvalidOperationException("effect-project-color-context-incomplete");
            }
            // 旧形式のコンテキストも、タイムラインカラースペースと出力色をホストで別々に確定する。
            var working = FreezeColor(value.WorkingDefinitions, value.WorkingEncoding, value.WorkingSemantics);
            var output = FreezeColor(value.WorkingDefinitions, value.Encoding, value.Semantics);
            return new(value.Project, value.ProcessingGeneration, value.Generation, working,
                new(value.OutputColorSpaceId, value.SdrWhiteNits, value.HdrPeakNits), value.InputSdrWhiteNits, output, value.TimelineHdrTargetPeakNits);
        }

        private static RgbColorDescription FreezeColor(IColorDefinitionView definitions, ColorEncoding encoding, ManagedEffectProcessingSemantics semantics)
        {
            var actual = RgbFrameDescriptionResolver.Create(definitions, encoding, semantics.ReferenceKind,
                RgbLuminanceState.Absolute, semantics.ReferenceWhiteNits, semantics.NominalPeakNits, requireInverse: true);
            return RgbFrameDescriptionResolver.Freeze(definitions, encoding, actual.Pixels, actual.Semantics);
        }
    }
}
