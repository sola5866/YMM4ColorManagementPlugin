namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning.Plans
{
    /// <summary>HDR の追記には末尾 moov が必要なので、FastStart は必ず最終ファイルを作る段階で適用します。</summary>
    internal sealed record OutputFinalizationPlan(bool RequiresHdrPatch, bool RequiresMux)
    {
        internal static OutputFinalizationPlan Create(WriterConfiguration configuration, ResolvedOutputTarget target)
        {
            bool patch = configuration.VideoEnabled && configuration.Metadata.IsSet;
            bool direct = configuration.VideoEnabled && !configuration.AudioEnabled && target.Container.Token == "mp4" && !patch;
            return new(patch, !direct);
        }
    }
}
