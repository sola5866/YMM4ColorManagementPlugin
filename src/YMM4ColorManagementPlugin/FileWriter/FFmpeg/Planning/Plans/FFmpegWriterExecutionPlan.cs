namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>ファクトリーが受理した設定から、映像・音声・出力色・GPU の可否をジョブの開始前に確定します。</summary>
    internal sealed record FFmpegWriterExecutionPlan(WriterFactoryOptions Factory, ResolvedEncodingPlan? Video,
        WriterResolvedOutput? Output, ResolvedOutputImagePlan? Image, GpuOutputSupportDecision? Support,
        VideoEncodingRoutePlan Candidate, FrameRateSchedule Schedule)
    {
        internal ResolvedAudioEncodingPlan? Audio => Factory.AudioPlan;
        internal ResolvedOutputTarget Target { get; } = Video?.OutputTarget ?? EncodingPlanResolver.ResolveOutputTarget(Factory.Configuration);

        internal static FFmpegWriterExecutionPlan Create(WriterFactoryOptions factory, string projectProfile,
            double white, double? peak, bool managed = false)
        {
            var c = factory.Configuration;
            if (!c.VideoEnabled)
            {
                return new(factory, null, null, null, null, default, default);
            }

            var output = OutputColorPlanResolver.Resolve(projectProfile, white, peak, c);
            var video = EncodingPlanResolver.Resolve(c, factory.Media, output.Display.EffectiveOutputColorSpaceId);
            var image = ResolvedOutputImagePlan.Resolve(video, output.Transform);
            return new(factory, video, output, image, GpuOutputSupportDecision.Evaluate(image),
                VideoEncodingRouteResolver.ResolveAutomatic(factory.Origin, video, image, managed),
                new(video.InputRate, video.OutputRate));
        }
    }
}
