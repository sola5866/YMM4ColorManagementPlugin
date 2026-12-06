using YukkuriMovieMaker.Plugin.FileSource.FFmpeg;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Preflight
{
    // 実行用のコピーだけを解決する。保存値と明示的な CLI ジョブに渡された設定は維持する。
    internal static class WriterFfmpegRuntime
    {
        internal static WriterConfiguration Resolve(WriterConfiguration raw)
            => string.IsNullOrWhiteSpace(raw.FfmpegPath)
                ? raw with { FfmpegPath = ResolveExecutable(raw.FfmpegPath) }
                : raw;

        internal static string ResolveExecutable(string path)
            => string.IsNullOrWhiteSpace(path) ? Path.GetFullPath(FFmpegResourceLocator.GetFFmpegExePath()) : path;
    }
}
