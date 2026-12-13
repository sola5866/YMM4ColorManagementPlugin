// ホストから届いた用途をプレビューと書き出しの分岐に使う。未指定の用途はいずれにも含めない。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Memory;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing
{
    internal sealed record InputFrameRequest(string SnapshotId, SourceColorAssignmentRequest Assignment, int Domain,
        CancellationToken CancellationToken, Action RequireCurrent)
    {
        internal bool IsExport => Domain == 2;
        internal bool IsPreview => Domain == 1;
        internal (long Device, long Queue)? OrderedDestination
        {
            get; init;
        }
        internal bool IsStandalone
        {
            get; init;
        }
    }

    internal sealed record InputCreationContext(InputMemoryHost ResourceMemory, CancellationToken CancellationToken, Action<Task> TrackCleanup);
}
