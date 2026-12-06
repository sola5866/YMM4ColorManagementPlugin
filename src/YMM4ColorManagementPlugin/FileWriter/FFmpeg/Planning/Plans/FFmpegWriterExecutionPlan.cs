namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>ファクトリーが受理した設定から、映像・音声・出力色・GPU の可否をジョブの開始前に確定します。</summary>
    internal sealed record FFmpegWriterExecutionPlan(WriterFactoryOptions Factory, ResolvedEncodingPlan? Video, ResolvedAudioEncodingPlan? Audio, WriterResolvedOutput? Output, ResolvedOutputImagePlan? Image, GpuOutputSupportDecision? Support)
    {
        internal static FFmpegWriterExecutionPlan Create(WriterFactoryOptions factory, string projectProfile, double white, double? peak)
        {
            var c = factory.Configuration;
            if (!c.VideoEnabled)
            {
                return new(factory, null, factory.AudioPlan, null, null, null);
            }

            var output = OutputColorPlanResolver.Resolve(projectProfile, white, peak, c);
            var video = EncodingPlanResolver.Resolve(c, factory.Media, output.Display.EffectiveOutputColorSpaceId);
            var image = ResolvedOutputImagePlan.Resolve(video, output.Transform);
            return new(factory, video, factory.AudioPlan, output, image, GpuOutputSupportDecision.Evaluate(image));
        }
    }
}
