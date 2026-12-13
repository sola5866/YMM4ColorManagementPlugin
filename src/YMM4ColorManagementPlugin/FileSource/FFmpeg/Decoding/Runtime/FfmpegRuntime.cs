// FFmpegの実行環境とネイティブライブラリの利用準備を行う。
using FFmpeg.AutoGen;
using System.IO;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg.Utilities;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime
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
                // 本体の音声入力と FFmpeg の初期化を共有するため、既定の参照先は本体の選択に従う。
                var root = string.IsNullOrWhiteSpace(requestedRoot)
                    ? Path.GetFullPath(FFmpegResourceLocator.GetFFmpegDllDirectory())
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
    }
}
