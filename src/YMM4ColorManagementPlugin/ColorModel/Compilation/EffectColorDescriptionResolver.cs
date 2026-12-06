using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorModel.Compilation
{
    /// <summary>エフェクトが要求する RGB の数値計画を解決し、確認済みの伝達関数から信号の種別を判定します。</summary>
    internal static class EffectColorDescriptionResolver
    {
        public static ResolvedRgbEncodingPlan Resolve(IColorDefinitionView definitions, EffectColorTarget target, bool requireInverse)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (target.Encoding is null || target.Semantics is null || target.Semantics.ReferenceKind == EffectReferenceKind.OpaqueLegacyCodeValue)
            {
                throw new NotSupportedException("effect-color-meaning-unavailable");
            }

            var encoding = target.Encoding;
            var reference = encoding.IsCanonical
                ? SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog)
                : encoding.Definition!;
            return ResolvedRgbEncodingPlan.Create(definitions, reference, encoding.Parameters,
                encoding.IsCanonical ? 100 : target.Semantics.ReferenceWhiteNits,
                target.Semantics.NominalPeakNits, requireInverse);
        }

        /// <summary>実画素の記述が渡された場合はそれを使い、省略された場合は計画に付属する互換経路用の記述を使います。</summary>
        public static EffectColorDescription Describe(IColorDefinitionView definitions, EffectColorTarget target,
            ResolvedRgbEncodingPlan plan, PixelEncoding? actual = null)
        {
            var kind = EffectSignalKind.Other;
            var snapshot = target.Encoding.IsCanonical ? null : BorrowedColorDefinitionSnapshot.Capture(definitions, target.Encoding.Definition!);
            if (snapshot is not null && TypedColorDefinition.Read(snapshot.Resolve(target.Encoding.Definition!)) is EncodingDefinition rgb)
            {
                var transfer = snapshot.Resolve(rgb.Transfer);
                var catalog = SharedColorPresetCatalog.GetBuiltIn();
                // 同じ ID の定義でも内容は変えられるため、組み込みの定義とダイジェストを突き合わせる。
                bool Matches(string id) => catalog.Documents.TryGetValue(id, out var embedded) && transfer.Digest == embedded.Digest;
                if (Matches("hlg") && plan.Plan.Transfer.Hlg is not null)
                {
                    kind = EffectSignalKind.Hlg;
                }
                else if (Matches("pq"))
                {
                    kind = EffectSignalKind.Pq;
                }
                else if (new[] { "srgb", "bt709", "gamma", "gamma-2.4", "gamma-2.2", "bt1886" }.Any(Matches))
                {
                    kind = EffectSignalKind.Sdr;
                }
            }
            return new(target.Encoding, actual ?? plan.Description, target.Semantics, kind);
        }
    }
}
