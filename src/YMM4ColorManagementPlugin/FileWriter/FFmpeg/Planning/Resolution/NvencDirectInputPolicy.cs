namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>NVENC 直接入力で確認済みの出力条件と、初期化前に確保する GPU 予算を決めます。</summary>
    internal static class NvencDirectInputPolicy
    {
        internal static bool SupportsEncoder(EncoderDescriptor descriptor)
            => descriptor.Arguments == EncoderArgumentKind.Nvenc && descriptor.Codec is "libx265" or "av1";

        internal static bool SupportsSizeAndRate(ResolvedEncodingPlan plan)
            => (plan.Layout.Width, plan.Layout.Height, plan.OutputRate) switch
            {
                (3840, 2160, { Numerator: 60, Denominator: 1 }) => true,
                (3840, 2160, { Numerator: 30, Denominator: 1 }) => plan.Configuration.BFrames is null,
                (1920, 1080, { Numerator: 60, Denominator: 1 }) => true,
                _ => false
            };

        internal static VideoEncodingRoutePlan ResolveCandidate(ResolvedEncodingPlan plan, bool automatic)
        {
            var c = plan.Configuration;
            if (EncoderControl.Speed(c) != "p4" || EncoderControl.Mode(c) != "cq" || c.Crf != 20
                || c.GopFrames is not null || c.BFrames is not (null or 2 or 4))
            {
                return new(false, "encoder-control");
            }

            // 1080p60 は直接入力できるが、長尺の転送時間に安定した改善がない。
            return automatic && plan.Layout.Width != 3840
                ? new(false, "performance-not-qualified") : new(true, "nvenc-candidate", GpuVendor.Nvidia);
        }

        internal static NativeInputReservation Estimate(ResolvedEncodingPlan plan, FrameMemoryBudget? budget, int inputDepth)
        {
            // 実際に NVENC が要求する並行面数と遅延は初期化時にこの上限と照合する。
            int limit = plan.Configuration.BFrames switch
            {
                2 => 12,
                4 => 20,
                _ => plan.Descriptor.Codec == "av1" ? 24 : 16
            };
            return NativeInputReservation.ForP010(plan, budget, inputDepth, GpuVendor.Nvidia,
                limit, 512L << 20, "writer-nvenc-p010");
        }
    }
}
