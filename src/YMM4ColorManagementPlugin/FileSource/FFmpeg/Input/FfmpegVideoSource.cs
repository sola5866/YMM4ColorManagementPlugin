// ホストが指定した素材色を一回の更新要求へ変換する。YMM4 の標準 Update にはこの指定がない。
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed partial class FfmpegVideoSource(FfmpegVideoInputSession session, RawVideoFacts signal) : IVideoColorSource
    {
        public Task Completion => session.Completion;
        internal FfmpegVideoInputSession Session => session;
        public TimeSpan Duration => session.Duration;
        public ID2D1Image Output => session.Output;
        public void Update(TimeSpan time) => session.UpdateStandard(time);
        public int GetFrameIndex(TimeSpan time) => session.GetFrameIndex(time);
        public int PrefetchFrameIndex(TimeSpan time, CancellationToken cancellation) => session.GetFrameIndex(time, cancellation);
        public int PrefetchPreviewFrame(TimeSpan time, CancellationToken cancellation) =>
            session.PrefetchPreviewFrame(time, cancellation);
        public void Reset() => session.Reset();
        public void Dispose() => session.Dispose();
    }
}
