namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Resolution
{
    /// <summary>必須の色変換と出力条件を検証した後に、直接エンコードを試せるか判定します。</summary>
    internal static class VideoEncodingRouteResolver
    {
        internal static VideoEncodingRoutePlan ResolveAutomatic(WriterExecutionOrigin origin, ResolvedEncodingPlan plan,
            ResolvedOutputImagePlan image, bool managed)
        {
            var candidate = Resolve(origin, plan, image, managed);
            // 1080p60 は直接入力できるが、長尺の転送時間に安定した改善がない。
            return candidate.IsNative && plan.Layout.Width != 3840
                ? new(false, "performance-not-qualified") : candidate;
        }

        internal static VideoEncodingRoutePlan Resolve(WriterExecutionOrigin origin, ResolvedEncodingPlan plan,
            ResolvedOutputImagePlan image, bool managed)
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
            if ((origin & (WriterExecutionOrigin.CommandOnly | WriterExecutionOrigin.AdditionalArguments)) != 0
                || c.CommandOnly || c.VideoOptions.Length != 0 || c.AudioOptions.Length != 0 || c.ContainerOptions.Length != 0)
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
            if (!plan.IsHardware || plan.Encoder is not ("hevc_nvenc" or "av1_nvenc"))
            {
                return new(false, "encoder");
            }
            if (plan.InputPixelFormat != "p010le" || plan.OutputPixelFormat != "p010le"
                || plan.Layout is not { PixelFormat: "yuv420", BitDepth: 10, Range: "limited", ChromaLocation: "left" })
            {
                return new(false, "pixel-format");
            }
            bool supportedSizeAndRate = (plan.Layout.Width, plan.Layout.Height, plan.OutputRate) switch
            {
                (3840, 2160, { Numerator: 60, Denominator: 1 }) => true,
                (3840, 2160, { Numerator: 30, Denominator: 1 }) => c.BFrames is null,
                (1920, 1080, { Numerator: 60, Denominator: 1 }) => true,
                _ => false
            };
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
            if (EncoderControl.Speed(c) != "p4" || EncoderControl.Mode(c) != "cq" || c.Crf != 20
                || c.GopFrames is not null || c.BFrames is not (null or 2 or 4))
            {
                return new(false, "encoder-control");
            }
            return new(true, "nvenc-candidate");
        }

        internal static VideoEncodingRoutePlan ResolveDevice(VideoEncodingRoutePlan candidate, NativeEncodingCapabilities capabilities)
            => !candidate.IsNative ? candidate : capabilities switch
            {
                { VerifiedRuntime: false } => new(false, "unverified-runtime"),
                { SameDevice: false } => new(false, "device-mismatch"),
                { IsWarp: true } => new(false, "software-adapter"),
                { SupportsP010: false } => new(false, "p010-unavailable"),
                { SufficientMemory: false } => new(false, "insufficient-memory"),
                _ => new(true, "nvenc-p010")
            };
    }
}
