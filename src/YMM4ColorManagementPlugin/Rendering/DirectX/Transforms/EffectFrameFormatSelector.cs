using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    /// <summary>資源を確保せずに形式境界での優先順を決めます。同順位なら宣言順を維持します。
    /// 候補をこの処理に渡す前に対応外の形式を除いてください。エフェクト内部の都合で順序は変えません。</summary>
    internal static class EffectFrameFormatSelector
    {
        internal static EffectColorDescription? Select(IReadOnlyList<EffectColorDescription> candidates,
            EffectColorDescription? available)
            => available is null ? candidates.FirstOrDefault()
                : candidates.FirstOrDefault(candidate => Same(candidate, available)) ?? candidates.FirstOrDefault();

        internal static bool Same(EffectColorDescription left, EffectColorDescription right)
            => SameRepresentation(left, right) && left.SignalKind == right.SignalKind;

        internal static bool SameRepresentation(EffectColorDescription left, EffectColorDescription right)
            => left.Encoding.Equals(right.Encoding) && left.Pixels == right.Pixels
                && left.Semantics.ReferenceKind == right.Semantics.ReferenceKind
                && left.Semantics.ReferenceWhiteNits == right.Semantics.ReferenceWhiteNits
                && left.Semantics.NominalPeakNits == right.Semantics.NominalPeakNits
                && left.RgbSemantics == right.RgbSemantics;
    }
}
