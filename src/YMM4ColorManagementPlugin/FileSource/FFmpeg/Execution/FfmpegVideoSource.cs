// ホストが指定した素材色を一回の更新要求へ変換する。YMM4 の標準 Update にはこの指定がない。
using Vortice.Direct2D1;
using YukkuriMovieMaker.Plugin.FileSource;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.SourceRgb.Planning;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed partial class FfmpegVideoSource(FfmpegVideoInputSession session, RawVideoFacts signal) : IVideoFileSource
    {
        public Task Completion => session.Completion;
        internal RawVideoFacts SourceFacts => signal;
        internal FfmpegVideoInputSession Session => session;
        public TimeSpan Duration => session.Duration;
        public ID2D1Image Output => session.Output;
        public void Update(TimeSpan time) => session.UpdateStandard(time);
        public int GetFrameIndex(TimeSpan time) => session.GetFrameIndex(time);
        public int PrefetchFrameIndex(TimeSpan time, CancellationToken cancellation) => session.GetFrameIndex(time, cancellation);
        public int PrefetchPreviewFrame(TimeSpan time, CancellationToken cancellation) =>
            session.PrefetchPreviewFrame(time, cancellation);
        public void Reset() => session.Reset();
        internal RawVideoFrame PrepareFrame(TimeSpan time, string snapshot,
            (int Mode, long Generation, int Primaries, int Transfer, int Matrix, int Range, bool Metadata, bool Inference, bool Fallback) assignment,
            int domain, CancellationToken cancellation, Action requireCurrent)
        {
            var request = new SourceColorAssignmentRequest((SourceColorAssignmentMode)assignment.Mode, assignment.Generation,
                (DecodedColorPrimaries)assignment.Primaries, (DecodedColorTransfer)assignment.Transfer,
                (DecodedColorMatrix)assignment.Matrix, (DecodedColorRange)assignment.Range,
                assignment.Metadata, assignment.Inference, assignment.Fallback);
            return session.PrepareFrame(time, new(snapshot, request, domain, cancellation, requireCurrent));
        }
        public void Dispose() => session.Dispose();
    }
}
