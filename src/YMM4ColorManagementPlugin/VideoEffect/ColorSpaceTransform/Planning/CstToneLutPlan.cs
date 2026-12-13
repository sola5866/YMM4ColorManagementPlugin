using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning
{

    // CST の設定から方式を選び、描画側の共通テーブルへ基準白を渡します。
    internal sealed record CstToneLutPlan(string Method, PqIndexedRgbToneMapping Mapping)
    {
        internal PqIndexedRgbToneLut Data => Mapping.Data;
        internal float Peak => (float)(Mapping.InputPeakNits / 100);
        internal float White => (float)(Mapping.OutputWhiteNits / 100);
        internal double WhiteNits => Mapping.OutputWhiteNits;

        internal static string? Choose(string method) => method is "Ymm4Hlg" or "Ymm4Pq" ? method : null;

        internal static CstToneLutPlan? Resolve(string method, double sdrWhiteNits)
            => Choose(method) is { } choice ? Load(choice, sdrWhiteNits) : null;

        internal static CstToneLutPlan Load(string method, double sdrWhiteNits)
            => new(method, Ymm4CompatibilityToneLuts.Create(method, sdrWhiteNits));
    }
}
