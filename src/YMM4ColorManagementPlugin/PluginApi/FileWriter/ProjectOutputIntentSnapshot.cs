namespace YMM4ColorManagementPlugin.PluginApi.FileWriter
{
    /// <summary>出力に使うカラースペース、SDR 基準白、HDR 目標ピークと、取得した設定世代です。</summary>
    internal sealed class ProjectOutputIntentSnapshot
    {
        public required string OutputColorSpaceId
        {
            get; init;
        }
        public required double SdrReferenceWhiteNits
        {
            get; init;
        }
        public required double HdrTargetPeakNits
        {
            get; init;
        }
        public required long Generation
        {
            get; init;
        }
        public required string Fingerprint
        {
            get; init;
        }
    }
}
