namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>必須の色変換と出力条件を検証した後に、直接エンコードを試せるか判定します。</summary>
    internal static class VideoEncodingRouteResolver
    {
        internal static VideoEncodingRoutePlan ResolveAutomatic(WriterExecutionOrigin origin, ResolvedEncodingPlan plan,
            ResolvedOutputImagePlan image, bool managed)
            => ResolveCore(origin, plan, image, managed, automatic: true);

        internal static VideoEncodingRoutePlan Resolve(WriterExecutionOrigin origin, ResolvedEncodingPlan plan,
            ResolvedOutputImagePlan image, bool managed)
            => ResolveCore(origin, plan, image, managed, automatic: false);

        private static VideoEncodingRoutePlan ResolveCore(WriterExecutionOrigin origin, ResolvedEncodingPlan plan,
            ResolvedOutputImagePlan image, bool managed, bool automatic)
        {
            if (!managed)
            {
                return new(false, "unmanaged");
            }
            if (origin == WriterExecutionOrigin.ExternalJob)
            {
                return new(false, "external-job");
            }

            var c = plan.Configuration;
            bool amf = plan.Descriptor.Arguments == EncoderArgumentKind.Amf;
            // コンテナー引数で許可されるのは FastStart のみ。AMF の最終 Mux なら映像の圧縮には影響しない。
            bool muxFastStart = amf && plan.Finalization.FastStart == FastStartStage.Mux;
            if ((origin & (WriterExecutionOrigin.CommandOnly | WriterExecutionOrigin.AdditionalArguments)) != 0
                || c.CommandOnly || c.VideoOptions.Length != 0 || c.AudioOptions.Length != 0
                || c.ContainerOptions.Length != 0 && !muxFastStart)
            {
                return new(false, "custom-command");
            }
            if (origin != WriterExecutionOrigin.DefaultExecutable)
            {
                return new(false, origin == WriterExecutionOrigin.ExplicitExecutable ? "explicit-executable" : "unknown-origin");
            }
            if (c.Container != "mp4" || c.AudioEnabled && c.AudioCodec != "aac")
            {
                return new(false, "container-or-audio");
            }

            if (!AmfDirectInputPolicy.SupportsEncoder(plan.Descriptor) && !NvencDirectInputPolicy.SupportsEncoder(plan.Descriptor))
            {
                return new(false, "encoder");
            }
            if (plan.InputPixelFormat != "p010le" || plan.OutputPixelFormat != "p010le"
                || plan.Layout is not { PixelFormat: "yuv420", BitDepth: 10, Range: "limited", ChromaLocation: "left" })
            {
                return new(false, "pixel-format");
            }

            bool supportedSizeAndRate = amf
                ? AmfDirectInputPolicy.SupportsSizeAndRate(plan) : NvencDirectInputPolicy.SupportsSizeAndRate(plan);
            if (image.RequiresResize || plan.InputRate != plan.OutputRate || !supportedSizeAndRate)
            {
                return new(false, "geometry-or-rate");
            }
            if (image.Profile is not ("sdr-bt709" or "hdr-bt2100-pq" or "hdr-bt2100-hlg")
                || image.ReferenceWhiteNits is not (100 or 203)
                || image.Profile != "sdr-bt709" && image.TargetPeakNits != 1000
                || c.OutputMapping is not { Tone.Method: "clip", Tone.Clip.Automatic: true, Gamut.Method: "clip" })
            {
                return new(false, "output-color");
            }

            return amf ? AmfDirectInputPolicy.ResolveCandidate(c) : NvencDirectInputPolicy.ResolveCandidate(plan, automatic);
        }

        internal static NativeInputReservation EstimateReservation(ResolvedEncodingPlan plan, FrameMemoryBudget? budget, int inputDepth)
            => plan.Descriptor.Arguments switch
            {
                EncoderArgumentKind.Nvenc => NvencDirectInputPolicy.Estimate(plan, budget, inputDepth),
                EncoderArgumentKind.Amf => AmfDirectInputPolicy.Estimate(plan, budget, inputDepth),
                _ => throw new NotSupportedException("No direct input reservation for this encoder.")
            };

        internal static VideoEncodingRoutePlan ResolveDevice(VideoEncodingRoutePlan candidate, NativeEncodingCapabilities capabilities)
            => !candidate.IsNative ? candidate : capabilities switch
            {
                { VerifiedRuntime: false } => new(false, "unverified-runtime"),
                { SameDevice: false } => new(false, "device-mismatch"),
                { IsWarp: true } => new(false, "software-adapter"),
                { SupportsP010: false } => new(false, "p010-unavailable"),
                { SufficientMemory: false } => new(false, "insufficient-memory"),
                _ => candidate with { Reason = candidate.Vendor == GpuVendor.Amd ? "amf-p010" : "nvenc-p010" }
            };
    }
}
