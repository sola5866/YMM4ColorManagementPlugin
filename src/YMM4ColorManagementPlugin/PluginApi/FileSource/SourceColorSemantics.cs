using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.FileSource
{
    internal sealed class VideoInputSourceSignal
    {
        public required string StorageId
        {
            get; init;
        }
        public required int BitDepth
        {
            get; init;
        }
        public required ColorPrimaries Primaries
        {
            get; init;
        }
        public required ColorTransfer Transfer
        {
            get; init;
        }
        public required ColorMatrix Matrix
        {
            get; init;
        }
        public required ColorRange Range
        {
            get; init;
        }
        public required double ReferenceWhiteNits
        {
            get; init;
        }
        public required double NominalPeakNits
        {
            get; init;
        }
    }

    internal enum SourceColorAxisProvenance
    {
        Unknown = 0,
        ReliableEmbeddedMetadata = 1,
        CodecContainerInference = 2,
        UserOverride = 3,
        ExplicitSavedFallback = 4,
        AssumedFallback = 5,
    }

    internal enum SourceExecutionDomain
    {
        Unknown = 0,
        Preview = 1,
        Export = 2,
    }

    internal sealed class VideoInputResolutionRequest
    {
        public required InputColorAssignmentMode AssignmentMode
        {
            get; init;
        }
        public required long AssignmentGeneration
        {
            get; init;
        }
        public required ColorPrimaries OverridePrimaries
        {
            get; init;
        }
        public required ColorTransfer OverrideTransfer
        {
            get; init;
        }
        public required ColorMatrix OverrideMatrix
        {
            get; init;
        }
        public required ColorRange OverrideRange
        {
            get; init;
        }
        public required bool AllowReliableEmbeddedMetadata
        {
            get; init;
        }
        public required bool AllowCodecContainerInference
        {
            get; init;
        }
        public required bool ContextUnavailableWhenUnresolved
        {
            get; init;
        }
        // デコード時の素材色情報のいずれかの軸が取得できないか未対応の場合、
        // 新しい参加側は、文書で定めた代替の入力解釈を使える。
        public bool AllowAssumedColorFallback
        {
            get; init;
        }
        private string? legacyFingerprint;
        internal Lazy<string>? LegacyFingerprint
        {
            get; init;
        }

        /// <summary>旧来の明示的な素材再処理に使う値です。通常の取得はホストの割当世代に従います。</summary>
        public string Fingerprint
        {
            get => Volatile.Read(ref legacyFingerprint) ?? LegacyFingerprint?.Value
                ?? LazyInitializer.EnsureInitialized(ref legacyFingerprint, () => InputColorAssignmentContract.ComputeResolutionFingerprint(
                    AssignmentMode, OverridePrimaries, OverrideTransfer, OverrideMatrix, OverrideRange, AssignmentGeneration));
            init => legacyFingerprint = value;
        }

        internal bool HasSameAssignment(VideoInputResolutionRequest other)
            => AssignmentGeneration == other.AssignmentGeneration
                && AssignmentMode == other.AssignmentMode
                && OverridePrimaries == other.OverridePrimaries
                && OverrideTransfer == other.OverrideTransfer
                && OverrideMatrix == other.OverrideMatrix
                && OverrideRange == other.OverrideRange
                && AllowReliableEmbeddedMetadata == other.AllowReliableEmbeddedMetadata
                && AllowCodecContainerInference == other.AllowCodecContainerInference
                && ContextUnavailableWhenUnresolved == other.ContextUnavailableWhenUnresolved
                && AllowAssumedColorFallback == other.AllowAssumedColorFallback;
        // 対応する VideoSource.Update のスコープが有効な間、ホストが実行時の紐付けを渡す。
        // これらは保存する割り当てに含めない。
        public string SourceSessionToken { get; init; } = "";
        public string PresentationKey { get; init; } = "";
        // 実行時専用の方針。従来のホストは Unknown のまま渡すため、
        // 参加側は操作中の短い待機時間を求める要求として扱う。
        public SourceExecutionDomain ExecutionDomain
        {
            get; init;
        }
    }

}
