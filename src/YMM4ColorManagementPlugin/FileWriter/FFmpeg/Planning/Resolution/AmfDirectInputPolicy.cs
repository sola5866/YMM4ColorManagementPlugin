namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>AMF の直接入力を検証済みの 4K60 設定に限定し、巡回する P010 面と内部処理の予算を決めます。</summary>
    internal static class AmfDirectInputPolicy
    {
        internal const int SurfaceLimit = 4;

        internal static bool SupportsEncoder(EncoderDescriptor descriptor)
            => descriptor.Arguments == EncoderArgumentKind.Amf && descriptor.Name is "hevc_amf" or "av1_amf";

        internal static bool SupportsSizeAndRate(ResolvedEncodingPlan plan)
            => plan.Layout is { Width: 3840, Height: 2160 } && plan.OutputRate is { Numerator: 60, Denominator: 1 };

        internal static bool SupportsControl(WriterConfiguration c)
            => EncoderControl.Speed(c) == "balanced" && c.GopFrames is null && c.BFrames is null
                && SupportsRateControl(c);

        private static bool SupportsRateControl(WriterConfiguration c)
            => (c.HardwareEncoder, EncoderControl.Mode(c)) switch
            {
                ("hevc_amf", "cqp") => c.Crf == 18,
                ("av1_amf", "cqp") => c.Crf == 80,
                ("av1_amf", "vbr") => c.VideoBitrate == 20_000_000
                    && c.MaximumVideoBitrate == 40_000_000 && c.VbvBufferBits is null,
                _ => false
            };

        internal static VideoEncodingRoutePlan ResolveCandidate(WriterConfiguration c)
        {
            if (!SupportsControl(c))
            {
                // 未検証のエンコーダーとレート制御の組み合わせには従来の除外理由を残す。
                return new(false, SupportsRateControl(c) ? "encoder-control" : "encoder");
            }

            return new(true, "amf-candidate", GpuVendor.Amd);
        }

        internal static NativeInputReservation Estimate(ResolvedEncodingPlan plan, FrameMemoryBudget? budget, int inputDepth)
            => NativeInputReservation.ForP010(plan, budget, inputDepth, GpuVendor.Amd,
                SurfaceLimit, 384L << 20, "writer-amf-p010");
    }
}
