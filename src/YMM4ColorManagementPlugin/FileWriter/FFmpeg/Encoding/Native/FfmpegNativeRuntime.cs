using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg.Utilities;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>ホストの選択と、実際に読み込まれたモジュールの両方を照合してから構造体に触れます。</summary>
    internal static class FfmpegNativeRuntime
    {
        private static readonly Lock gate = new();
        internal static NativeVideoFactory Factory { get; } = new(TryVerify,
            (device, plan, path, fastStart, limit) => new NvencVideoEncoder(device, plan.Configuration, plan, path, fastStart, limit));

        private static bool TryVerify(string executable)
        {
            try
            {
                return Verify(executable);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException
                or BadImageFormatException or TypeLoadException or TypeInitializationException or EntryPointNotFoundException
                or NotSupportedException or InvalidOperationException)
            {
                return false;
            }
        }

        private const string ExecutableHash = "FE5A8142F2EA8BC0B347FF55ACDF8BD73C260E5BEAC86BD680DD7CE27C7ACE53";
        private static readonly (string Name, string[] Exports)[] libraries =
        [
            ("avutil-60.dll", ["avutil_version", "av_strerror", "av_hwdevice_ctx_alloc", "av_hwdevice_ctx_init",
                "av_hwframe_ctx_alloc", "av_hwframe_ctx_init", "av_hwframe_get_buffer", "av_buffer_ref", "av_buffer_unref",
                "av_frame_alloc", "av_frame_ref", "av_frame_unref", "av_frame_free", "av_frame_is_writable", "av_opt_set", "av_opt_get_int"]),
            ("avcodec-62.dll", ["avcodec_version", "avcodec_find_encoder_by_name", "avcodec_alloc_context3", "avcodec_open2",
                "avcodec_free_context", "avcodec_send_frame", "avcodec_receive_packet", "av_packet_alloc", "av_packet_unref",
                "av_packet_free", "av_packet_rescale_ts", "avcodec_parameters_from_context", "avcodec_parameters_copy",
                "av_bsf_list_parse_str", "av_bsf_init", "av_bsf_send_packet", "av_bsf_receive_packet", "av_bsf_free"]),
            ("avformat-62.dll", ["avformat_version", "avformat_alloc_output_context2", "avformat_new_stream", "avio_open",
                "avio_closep", "avformat_write_header", "av_interleaved_write_frame", "av_write_trailer", "avformat_free_context"])
        ];

        internal static bool Verify(string executable)
        {
            lock (gate)
            {
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(FFmpegResourceLocator.GetFFmpegDllDirectory()));
                if (!SamePath(executable, FFmpegResourceLocator.GetFFmpegExePath()) ||
                    !SamePath(executable, Path.Combine(root, "ffmpeg.exe")) ||
                    typeof(ffmpeg).Assembly.GetName().Version != new Version(8, 0, 0, 1) ||
                    libraries.Any(item => !File.Exists(Path.Combine(root, item.Name))) ||
                    !ModulesMatch(root, requireAll: false))
                {
                    return false;
                }

                // AutoGen の未設定時の既定値は実行ファイルのディレクトリ。設定済みの別ランタイムは変更しない。
                if (!string.IsNullOrWhiteSpace(ffmpeg.RootPath) && !SamePath(ffmpeg.RootPath, root) &&
                    (!SamePath(ffmpeg.RootPath, AppContext.BaseDirectory) ||
                    libraries.Any(item => File.Exists(Path.Combine(ffmpeg.RootPath, item.Name)))))
                {
                    return false;
                }

                using var file = File.OpenRead(executable);
                if (Convert.ToHexString(SHA256.HashData(file)) != ExecutableHash)
                {
                    return false;
                }

                FFmpegModule.EnsureInitialized(root);
                if (!FFmpegModule.IsAvailable() || !ModulesMatch(root, requireAll: false))
                {
                    return false;
                }

                ffmpeg.RootPath = root;
                return ffmpeg.avcodec_version() == 0x3E1D65 && ffmpeg.avformat_version() == 0x3E0D66 &&
                    ffmpeg.avutil_version() == 0x3C1E64 && ModulesMatch(root, requireAll: true);
            }
        }

        private static bool SamePath(string a, string b) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

        private static bool ModulesMatch(string root, bool requireAll)
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var modules = process.Modules.Cast<ProcessModule>().ToArray();
            foreach (var (name, exports) in libraries)
            {
                var loaded = modules.Where(m => name.Equals(m.ModuleName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (loaded.Length == 0 && !requireAll)
                {
                    continue;
                }

                if (loaded.Length != 1 || !SamePath(loaded[0].FileName, Path.Combine(root, name)) ||
                    exports.Any(symbol => !NativeLibrary.TryGetExport(loaded[0].BaseAddress, symbol, out _)))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
