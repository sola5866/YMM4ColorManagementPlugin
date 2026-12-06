using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    internal enum VideoInputCommitResult
    {
        AppliedCanonical, ContextUnavailable, RejectedStale, RejectedContract
    }

    internal sealed class VideoInputPolicy
    {
        public required bool ManagedPipelineEnabled
        {
            get; init;
        }
        public required bool ManualHighPrecisionConversionEnabled
        {
            get; init;
        }
        public required bool PqInputEnabled
        {
            get; init;
        }
        public required bool HlgInputEnabled
        {
            get; init;
        }
        public required bool SdrInputEnabled
        {
            get; init;
        }
        public required string ParticipationMode
        {
            get; init;
        }
        public required string FallbackInputProfile
        {
            get; init;
        }
        public required string SdrRangeMode
        {
            get; init;
        }
        public required string SdrTransferMode
        {
            get; init;
        }
        public required string SdrGamutMode
        {
            get; init;
        }
        public required double SdrWhiteNits
        {
            get; init;
        }
        public required double HlgNominalPeakNits
        {
            get; init;
        }
        public required double HlgSystemGamma
        {
            get; init;
        }
        public required long Generation
        {
            get; init;
        }
    }

    internal sealed class VideoInputResolutionSnapshotStaleException : InvalidOperationException
    {
        public VideoInputResolutionSnapshotStaleException() : base("video-input-resolution-snapshot-stale") { }
    }

    internal interface IVideoInputFrameTransaction : IDisposable
    {
        VideoInputCommitResult Result
        {
            get;
        }
        ColorFrameInfo? Frame
        {
            get;
        }
        /// <summary>見える出力の切り替えから変更不可のコンテキストの公開まで、ホストが公開ゲートを保持します。
        /// 受け付け中は出力を借用し、コミット時に独立した保持参照を取得します。ロールバックで
        /// 元のグラフに戻します。失敗時は公開を無効化し、接続されている可能性があるリースを終了まで保持します。
        /// 見える出力を切り替える前に、ホストは同じ公開ゲートの下で接続の BindingStamp を再検証します。</summary>
        void CommitOutputAtomic(IColorFrame output, Action connectOutput, Action rollbackOutput);
        void Abort(string reason);
    }
}
