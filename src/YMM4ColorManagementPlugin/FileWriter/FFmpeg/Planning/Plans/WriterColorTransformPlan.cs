using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>ファイルの色タグと公開 SDK に渡す出力色を同じ選択から確定します。</summary>
    internal sealed class WriterColorTransformPlan
    {
        private static readonly RgbGamut wide = new(RgbPrimaries.Bt2020, WhitePoint.D65);
        private static readonly TransferFunction gamma = TransferFunction.Gamma(2.4);
        private static readonly TransferFunction hlg = TransferFunction.Hlg(1000, 1.2);

        internal string Profile { get; }
        internal double White { get; }
        internal double Peak { get; }
        internal ColorSpace Space { get; }
        internal ColorMapping Mapping { get; }

        internal WriterColorTransformPlan(string profile, double white, double? peak, OutputMappingSettings mapping)
        {
            if (!double.IsFinite(white) || white <= 0 || white > 10000)
            {
                throw new ArgumentOutOfRangeException(nameof(white));
            }

            Profile = profile;
            White = white;
            Peak = profile.StartsWith("hdr-", StringComparison.Ordinal) ? peak ?? double.NaN : white;
            if (!double.IsFinite(Peak) || Peak <= 0 || Peak > 10000)
            {
                throw new ArgumentOutOfRangeException(nameof(peak));
            }

            Space = profile switch
            {
                "sdr-bt709" => ColorSpace.Rgb(RgbGamut.Srgb, gamma, LuminanceDefinition.ReferenceWhite(white)),
                "srgb" => ColorSpace.Rgb(RgbGamut.Srgb, TransferFunction.Srgb, LuminanceDefinition.ReferenceWhite(white)),
                "sdr-bt2020" => ColorSpace.Rgb(wide, gamma, LuminanceDefinition.ReferenceWhite(white)),
                "hdr-bt2100-pq" => ColorSpace.Rgb(wide, TransferFunction.Pq, LuminanceDefinition.Absolute(white, 10000)),
                "hdr-bt2100-hlg" => ColorSpace.Rgb(wide, hlg, LuminanceDefinition.Absolute(white, 1000)),
                _ => throw new ArgumentException("Unsupported delivery color space.", nameof(profile))
            };
            Mapping = mapping.Effective().ResolveOutputMapping(Peak);
        }

        // 対応外でも設定画面は白・ピークを表示し、手動の納品色を選択できる。
        // プロジェクトに合わせる場合は OutputColorPlanResolver が対応する納品色を必ず検査する。
        internal static string ProjectProfile(ColorSpace space) => (space.Gamut, space.Transfer) switch
        {
            var (g, t) when g == RgbGamut.Srgb && t == gamma => "sdr-bt709",
            var (g, t) when g == RgbGamut.Srgb && t == TransferFunction.Srgb => "srgb",
            var (g, t) when g == wide && t == gamma => "sdr-bt2020",
            var (g, t) when g == wide && t == TransferFunction.Pq => "hdr-bt2100-pq",
            var (g, t) when g == wide && t == hlg => "hdr-bt2100-hlg",
            _ => "unsupported-project-output"
        };
    }
}
