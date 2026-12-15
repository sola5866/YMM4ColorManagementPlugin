using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Arguments
{
    /// <summary>実行時と同じ引数の組み立てを使い、仮の入出力名から画面に表示する部分を取り出します。</summary>
    internal static class WriterCommandPreviewBuilder
    {
        internal static WriterCommandPreview Build(WriterPreviewRequest request)
        {
            var c = request.Configuration;
            var media = request.Media;
            string video;
            if (!c.VideoEnabled)
            {
                video = "";
            }
            else
            {
                var args = FfmpegArgumentBuilder.Video(request.VideoPlan ?? throw new InvalidDataException("Video preview requires a resolved plan."), "<intermediate.mp4>").ToList();
                video = WriterCommands.Join(args.Skip(args.IndexOf("-c:v")).SkipLast(1)) + " -loglevel warning";
            }
            string audio = "";
            bool previewCopy = request.VideoPlan?.Finalization.CopyFilter is not null;
            if (c.AudioEnabled || previewCopy)
            {
                var args = (c.VideoEnabled ? MuxArgumentBuilder.Build(request.VideoPlan ?? throw new InvalidDataException("Video preview requires a resolved plan."), Math.Max(1, request.FrameLength), 1, "<video>", "<audio>", "<output>", out _)
                    : MuxArgumentBuilder.AudioOnly(c, media, request.OutputTarget, 1, "<audio>", "<output>")).ToList();
                if (previewCopy)
                {
                    // 音声がなければ最終コンテナーと FastStart も映像欄に表示する。
                    var copy = args.Skip(args.IndexOf("-c:v")).SkipLast(1).TakeWhile(arg => arg != "-map");
                    video += Environment.NewLine + WriterCommands.Join(copy);
                }
                if (c.AudioEnabled)
                {
                    audio = WriterCommands.Join(args.Skip(args.IndexOf("-c:a")).SkipLast(1)) + " -loglevel warning";
                }
            }
            return new(video, audio);
        }
    }
}
