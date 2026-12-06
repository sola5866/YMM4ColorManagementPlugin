using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning
{
    // セッションが所有する変更不可の色変換準備。
    // フレームの操作権限、ネイティブ資源、デバイスの実行可否、公開世代は保持しない。
    internal sealed record PreparedCanonicalPlan(
        DecodedStorageDescriptor Storage,
        DecodedSourceColorEvidence Evidence,
        SourceColorAssignmentRequest Assignment,
        SourceColorResolution Resolution,
        SourceRgbReconstructionPlan Plan)
    {
        internal bool Matches(DecodedStorageDescriptor storage, DecodedSourceColorEvidence evidence,
            SourceColorAssignmentRequest assignment) =>
            Storage == storage && Evidence == evidence && Assignment == assignment;
    }
}
