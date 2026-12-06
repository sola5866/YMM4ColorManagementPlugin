using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Placement;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Effects
{
    /// <summary>実際に準備・配置した入力を固定します。素材の色タグから適用済みの変換曲線を推定しません。</summary>
    internal static class EffectInputInterpretationFactory
    {
        internal static ManagedInputInterpretation FromProgram(string sourceId, string kind, ColorEncodingPlan program,
            InputPlacementPlan placement, bool standardGeneratedBasis = false)
        {
            var semantics = Describe(program);
            var source = new ManagedInputSource(sourceId, kind, ColorEncoding.FromProgram(program), semantics, placement.SdrWhiteNits);
            var interpretation = program.HasInverse && program.Encoding.Scope == DefinitionScope.Catalog
                ? ManagedInputInterpretation.FromSource(source) : ManagedInputInterpretation.UnavailableFromSource(source);
            if (!standardGeneratedBasis)
            {
                return interpretation;
            }

            var srgb = SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog);
            return interpretation.WithSourceBasis(new(srgb, new(placement.SdrWhiteNits)),
                new(EffectReferenceKind.DisplayReferred, placement.SdrWhiteNits, placement.SdrWhiteNits));
        }
        private static ManagedEffectProcessingSemantics Describe(ColorEncodingPlan program)
        {
            var hlg = program.Transfer.Hlg;
            var pq = program.Encoding.Scope == DefinitionScope.Catalog && program.Encoding.Id.EndsWith("-pq", StringComparison.Ordinal);
            return new(hlg is not null ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                hlg is not null || pq ? 100 : program.Parameters.SdrWhiteNits,
                hlg?.PeakNits ?? (pq ? 10000 : program.Parameters.SdrWhiteNits));
        }
        internal static ManagedInputInterpretation FromVideo(string session, VideoSourceColorInfo source, InputPlacementPlan placement, EffectColorDescription actual)
        {
            ArgumentNullException.ThrowIfNull(actual);
            return ManagedInputInterpretation.FromSource(new(session, "video", actual.Encoding, actual.Semantics,
                placement.SdrWhiteNits, source, declaredMaxCllNits: source.MaxCllNits));
        }
    }
}
