// FFmpegの実行環境とネイティブライブラリの利用準備を行う。
using FFmpeg.AutoGen;
using System.IO;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg.Utilities;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding
{
    internal static class FfmpegRuntime
    {
        internal const string RuntimeRootEnvironmentVariable = "YMM4_VIDEO_INPUT_FFMPEG_ROOT";
        private static readonly object Gate = new();
        private static readonly string[] RequiredFiles =
            ["avcodec-62.dll", "avformat-62.dll", "avutil-60.dll"];

        internal static void EnsureLoaded(string? explicitRoot = null)
        {
            lock (Gate)
            {
                var requestedRoot = explicitRoot ?? Environment.GetEnvironmentVariable(RuntimeRootEnvironmentVariable);
                var root = string.IsNullOrWhiteSpace(requestedRoot)
                    ? GetDefaultRoot()
                    : Path.GetFullPath(requestedRoot);
                if (RequiredFiles.Any(name => !File.Exists(Path.Combine(root, name))))
                {
                    throw new FileNotFoundException("The verified YMM4 FFmpeg runtime is incomplete.", root);
                }

                if (!string.IsNullOrWhiteSpace(ffmpeg.RootPath)
                    && RequiredFiles.All(name => File.Exists(Path.Combine(ffmpeg.RootPath, name)))
                    && !Path.GetFullPath(ffmpeg.RootPath).Equals(root, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("FFmpeg was already configured from a different complete runtime root.");
                }

                FFmpegModule.EnsureInitialized(root);
                if (!FFmpegModule.IsAvailable())
                {
                    throw new InvalidOperationException("The verified YMM4 FFmpeg runtime is unavailable.");
                }

                ffmpeg.RootPath = root;
            }
        }

        private static string GetDefaultRoot()
        {
            // 本体に同梱された FFmpeg を優先し、同梱されない環境では YMM4 の取得先を使う。
            var bundled = Path.Combine(AppContext.BaseDirectory, "Resources", "bin", "x64", "ffmpeg");
            return RequiredFiles.All(name => File.Exists(Path.Combine(bundled, name)))
                ? bundled
                : Path.GetFullPath(FFmpegResourceLocator.GetFFmpegDllDirectory());
        }
    }
}
