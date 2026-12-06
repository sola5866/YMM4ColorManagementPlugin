
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    internal enum GpuOutputProfile
    {
        None,
        Sdr,
        Pq,
        Hlg,
    }

    /// <summary>出力計画を GPU 経路で処理できるか静的に判定します。実行環境のデバイスと資源の対応判定は別に行います。</summary>
    internal sealed record GpuOutputSupportDecision(
        bool IsSupported,
        GpuOutputProfile Profile,
        string Stage,
        string ReasonCode)
    {
        // n *= White / luma の計算で、非ゼロの FP16 入力成分が正規化数に収まるようにする。
        // 係数 2 は FP32 の丸めを見込んだ余裕で、GPU 演算の可否判定に使う。
        // Writer の保存設定が許容する白輝度の範囲は別に定める。
        internal static readonly double MinimumSdrWhiteNits =
            2 * Math.ScaleB(1.0, -126) * (double)Half.MaxValue / (double)Half.Epsilon;

        internal static GpuOutputSupportDecision Evaluate(ResolvedOutputImagePlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var transform = plan.ColorTransform;
            var expectedPrimaries = plan.Profile is "sdr-bt709" or "srgb" ? "bt709" : "bt2020";
            if (plan.WhitePoint != "D65"
                || plan.Primaries != expectedPrimaries
                || plan.ReferenceWhiteNits != transform.White
                || plan.TargetPeakNits != transform.Peak
                || plan.ColorTransformIdentity != transform.Identity)
            {
                return Unsupported("color-transform", "unsupported-color-transform");
            }

            var profile = plan.Profile switch
            {
                "sdr-bt709" when transform.Profile == "sdr-bt709"
                    && transform.Peak == transform.White && plan.Transfer == "bt709" => GpuOutputProfile.Sdr,
                "sdr-bt2020" when transform.Profile == plan.Profile && transform.Peak == transform.White && plan.Transfer == "bt2020-10" => GpuOutputProfile.Sdr,
                "srgb" when transform.Profile == plan.Profile && transform.Peak == transform.White && plan.Transfer == "iec61966-2-1" => GpuOutputProfile.Sdr,
                "hdr-bt2100-pq" when transform.Profile == plan.Profile
                    && plan.Transfer == "smpte2084" && plan.AllowsStaticHdrMetadata => GpuOutputProfile.Pq,
                "hdr-bt2100-hlg" when transform.Profile == plan.Profile
                    && plan.Transfer == "arib-std-b67" && !plan.AllowsStaticHdrMetadata => GpuOutputProfile.Hlg,
                _ => GpuOutputProfile.None,
            };
            if (profile == GpuOutputProfile.Sdr && transform.White < MinimumSdrWhiteNits)
            {
                return Unsupported("color-transform", "unrepresentable-sdr-white", profile);
            }

            if (profile == GpuOutputProfile.None)
            {
                return Unsupported("color-transform", "unsupported-color-transform");
            }

            if (plan.Mapping.Tone != transform.Tone || plan.Mapping.Gamut != transform.Gamut
                || plan.Mapping.Domain != WriterOutputMappingPlan.ProcessingDomain
                || plan.Mapping.Identity != transform.Identity
                || plan.Mapping.Tone is not "mobius" and not "clip"
                || plan.Mapping.Gamut is not "clip" and not "luminance-soft")
            {
                return Unsupported("output-mapping", "unsupported-output-mapping", profile);
            }

            var layout = plan.Layout;
            var packingSupported = layout.SignalBitDepth is 8 or 10
                && layout.PixelFormat is "rgb" or "yuv420" or "yuv422" or "yuv444"
                && layout.Range is "full" or "limited"
                && layout.Storage.PixelFormat is "nv12" or "p010le" or "rgb24" or "gbrp" or "gbrp10le"
                    or "yuv420p" or "yuv420p10le" or "yuv422p" or "yuv422p10le" or "yuv444p" or "yuv444p10le";
            return packingSupported
                ? new(true, profile, "complete", "supported")
                : Unsupported("packing", "unsupported-packing", profile);
        }

        private static GpuOutputSupportDecision Unsupported(
            string stage,
            string reasonCode,
            GpuOutputProfile profile = GpuOutputProfile.None) =>
            new(false, profile, stage, reasonCode);
    }
}
