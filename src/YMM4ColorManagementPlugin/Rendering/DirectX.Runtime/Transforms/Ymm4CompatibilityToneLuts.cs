using System.IO;

#if YMM4_CST_STANDALONE
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
#endif
{
    /// <summary>同じビルドで生成された互換トーンの格子を一度だけ読み込みます。</summary>
    internal static class Ymm4CompatibilityToneLuts
    {
        private static readonly Lazy<PqIndexedRgbToneLut> hlg = new(() => Read("Ymm4Hlg"));
        private static readonly Lazy<PqIndexedRgbToneLut> pq = new(() => Read("Ymm4Pq"));

        internal static PqIndexedRgbToneMapping Create(string method, double outputWhiteNits) => method switch
        {
            "Ymm4Hlg" => new(hlg.Value, 1000, outputWhiteNits),
            "Ymm4Pq" => new(pq.Value, 10000, outputWhiteNits),
            _ => throw new ArgumentOutOfRangeException(nameof(method)),
        };

        private static PqIndexedRgbToneLut Read(string method)
        {
            using var stream = typeof(Ymm4CompatibilityToneLuts).Assembly.GetManifestResourceStream("YMM4ColorManagementPlugin.Cst." + method)
                ?? throw new InvalidDataException("cst-tone-lut-missing:" + method);
            return PqIndexedRgbToneLut.ReadPackedRgba16(stream);
        }
    }
}
