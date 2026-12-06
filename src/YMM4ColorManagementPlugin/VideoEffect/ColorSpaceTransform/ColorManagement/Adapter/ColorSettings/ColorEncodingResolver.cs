using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings
{
    // 数値を解決する一回の呼び出しで、色定義と処理器のキャッシュを借りる。
    // フレームのメタデータ、処理のトランザクション、ネイティブ資源は保持しない。
    internal readonly struct ColorEncodingResolver(IColorDefinitionView definitions, ColorEncodingPlanCache? numericCache)
    {
        internal static readonly ColorDefinitionView BuiltInView = new(SharedColorPresetCatalog.GetBuiltIn());
        // キャッシュには組み込みの不変な数値係数だけを置く。フレームのメタデータと外部定義はその都度参照する。
        private static readonly Lazy<ColorEncodingPlan> canonicalProgram = new(() =>
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            return ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog),
                catalog.GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog), new EncodingParameters(100));
        });
        private readonly ColorDefinitionCatalog catalog = SharedColorPresetCatalog.GetBuiltIn();
        private readonly ColorDefinitionView view = BuiltInView;
        private readonly ColorEncodingPlan canonical = canonicalProgram.Value;
        internal ColorEncodingPlan Canonical => canonical;

        internal ColorEncodingPlan Compile(ColorEncoding value) => value.IsCanonical ? canonical
            : numericCache?.Compile(definitions, value.Definition!, value.Parameters) ?? ColorEncodingCompiler.Compile(definitions, value.Definition!, value.Parameters);
        internal (EncodingReference Reference, EncodingParameters Parameters) Choice(ColorEncodingChoice value)
        {
            var reference = CstEncodingDefinitions.Resolve(value.GamutId, value.TransferId);
            var parameters = new EncodingParameters(value.ReferenceWhiteNits,
                value.TransferId == "gamma" ? new Dictionary<string, double> { ["gamma"] = value.Gamma } : null,
                sceneUnitNits: value.SceneUnitNits,
                hlgPeakNits: value.TransferId == "hlg" ? value.NominalPeakNits : null,
                hlgSystemGamma: value.TransferId == "hlg" ? value.HlgSystemGamma : null);
            return (reference, parameters);
        }
        internal ColorEncodingPlan CompileChoice(ColorEncodingChoice value)
        {
            var choice = Choice(value);
            return numericCache?.Compile(view, choice.Reference, choice.Parameters)
                ?? ColorEncodingCompiler.Compile(view, choice.Reference, choice.Parameters);
        }
        internal ResolvedRgbEncodingPlan? Prepare(ColorEncoding value, ManagedEffectProcessingSemantics semantics)
        {
            // 処理上の色の意味が旧形式または不整合でも、数値上の計画は準備できる。
            // 実行時に計画と処理上の色の意味を組み合わせて検証し、不整合なら従来どおり拒否する。
            try
            {
                var reference = value.IsCanonical ? canonical.Encoding : value.Definition!;
                var parameters = value.IsCanonical ? canonical.Parameters : value.Parameters;
                return numericCache?.Prepare(definitions, reference, parameters, semantics.ReferenceWhiteNits, semantics.NominalPeakNits)
                    ?? ResolvedRgbEncodingPlan.Create(definitions, reference, parameters, semantics.ReferenceWhiteNits, semantics.NominalPeakNits, requireInverse: true);
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }
        private static ColorEncodingChoice Describe(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics,
            ColorDefinitionDocument? document)
        {
            var gamut = "bt2020-d65";
            var transfer = "linear";
            if (document is not null)
            {
                if (TypedColorDefinition.Read(document) is not EncodingDefinition rgb)
                {
                    throw new NotSupportedException("cst-custom-axis-inheritance-unsupported");
                }

                gamut = rgb.Primaries.Id;
                transfer = rgb.Transfer.Id;
            }
            return new(gamut, transfer, encoding.Parameters.TransferParameters.GetValueOrDefault("gamma", 2.4),
                semantics.ReferenceKind, semantics.ReferenceWhiteNits, semantics.NominalPeakNits, encoding.Parameters.HlgSystemGamma);
        }
        internal ColorEncodingChoice Basis(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics, bool requiresAxes)
        {
            if (encoding.IsCanonical)
            {
                return Describe(encoding, semantics, document: null);
            }

            var reference = encoding.Definition!;
            if (reference.Scope == DefinitionScope.Catalog
                && catalog.TryGetDocument(reference.Id, out var known) && known.Digest == reference.Digest)
            {
                return Describe(encoding, semantics, known);
            }

            if (requiresAxes)
            {
                throw new NotSupportedException("cst-custom-axis-inheritance-unsupported");
            }

            return new("bt2020-d65", "linear", 1, semantics.ReferenceKind,
                semantics.ReferenceWhiteNits, semantics.NominalPeakNits, null);
        }
    }

    internal sealed record ColorEncodingChoice(string GamutId, string TransferId, double Gamma, EffectReferenceKind ReferenceKind,
        double ReferenceWhiteNits, double NominalPeakNits, double? HlgSystemGamma)
    {
        internal double? SceneUnitNits
        {
            get; init;
        }
        internal ManagedEffectProcessingSemantics Semantics => new(ReferenceKind, ReferenceWhiteNits, NominalPeakNits);
    }
}
