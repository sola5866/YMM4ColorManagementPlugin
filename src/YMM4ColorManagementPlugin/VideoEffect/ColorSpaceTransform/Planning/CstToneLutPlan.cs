#if YMM4_CST_STANDALONE
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
#else
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
#endif

#if YMM4_CST_STANDALONE
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning
#else
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing
#endif
{

    // CST の設定から方式を選び、描画側の共通テーブルへ基準白を渡します。
    internal sealed record CstToneLutPlan(string Method, PqIndexedRgbToneMapping Mapping)
    {
        internal PqIndexedRgbToneLut Data => Mapping.Data;
        internal float Peak => (float)(Mapping.InputPeakNits / 100);
        internal float White => (float)(Mapping.OutputWhiteNits / 100);
        internal double WhiteNits => Mapping.OutputWhiteNits;

#if YMM4_CST_STANDALONE
        internal static string? Choose(string method) => method is "Ymm4Hlg" or "Ymm4Pq" ? method : null;

        internal static CstToneLutPlan? Resolve(string method, double sdrWhiteNits)
            => Choose(method) is { } choice ? Load(choice, sdrWhiteNits) : null;
#endif

        internal static CstToneLutPlan Load(string method, double sdrWhiteNits)
            => new(method, Ymm4CompatibilityToneLuts.Create(method, sdrWhiteNits));
    }
}
