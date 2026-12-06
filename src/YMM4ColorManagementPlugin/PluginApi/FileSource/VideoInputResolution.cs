namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    /// <summary>動画入力で解決対象となった要求と、解決時に発行された識別子です。</summary>
    internal sealed class VideoInputResolutionSnapshot
    {
        public required string SnapshotId
        {
            get; init;
        }
        public required VideoInputResolutionRequest Request
        {
            get; init;
        }
    }
}
