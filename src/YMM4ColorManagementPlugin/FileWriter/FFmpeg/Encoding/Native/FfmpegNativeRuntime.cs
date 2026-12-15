using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Runtime;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg;
using YukkuriMovieMaker.Plugin.FileSource.FFmpeg.Utilities;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Native
{
    /// <summary>ホストの選択と、実際に読み込まれたモジュールの両方を照合してから構造体に触れます。</summary>
    internal static unsafe class FfmpegNativeRuntime
    {
        private static readonly Lock gate = new();
        private static volatile bool canQueryPixelFormats;
        internal static bool CanQueryPixelFormats => canQueryPixelFormats;
        internal static NativeVideoFactory Factory { get; } = new(Verify,
            (device, plan, path, limit) => plan.Descriptor.Arguments switch
            {
                EncoderArgumentKind.Nvenc => new NvencVideoEncoder(device, plan, path, limit),
                EncoderArgumentKind.Amf => new AmfVideoEncoder(device, plan, path, limit),
                _ => throw new NotSupportedException(plan.Encoder)
            });

        internal static NativeRuntimeCheck Verify(string executable)
        {
            try
            {
                lock (gate)
                {
                    return VerifyCore(executable);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException
                or BadImageFormatException or TypeLoadException or TypeInitializationException or EntryPointNotFoundException
                or NotSupportedException or InvalidOperationException)
            {
                return new(false, "runtime-load", error.Message);
            }
        }

        private sealed record Library(string Name, int Major, int MinimumMinor, int MinimumMicro, string VersionExport, string[] Exports);

        // 8.0.0.1 が参照する公開構造体のフィールド配置を、下限の DLL と参照版で照合済み。
        // 同じメジャーの後続版では、FFmpeg が既存の公開フィールドと enum の ABI を維持する。
        private static readonly Library[] libraries =
        [
            new("swresample-6.dll", 6, 0, 100, "swresample_version", []),
            new("avutil-60.dll", 60, 3, 100, "avutil_version", ["av_strerror", "av_hwdevice_ctx_alloc", "av_hwdevice_ctx_init",
                "av_hwframe_ctx_alloc", "av_hwframe_ctx_init", "av_hwframe_get_buffer", "av_buffer_ref", "av_buffer_unref",
                "av_frame_alloc", "av_frame_ref", "av_frame_unref", "av_frame_free", "av_frame_is_writable", "av_opt_set", "av_opt_get_int", "av_dict_set"]),
            new("avcodec-62.dll", 62, 3, 101, "avcodec_version", ["avcodec_find_encoder_by_name", "avcodec_get_hw_config", "avcodec_alloc_context3", "avcodec_open2",
                "avcodec_free_context", "avcodec_send_frame", "avcodec_receive_packet", "av_packet_alloc", "av_packet_unref",
                "av_packet_free", "av_packet_rescale_ts", "avcodec_parameters_from_context", "avcodec_parameters_copy",
                "av_bsf_list_parse_str", "av_bsf_init", "av_bsf_send_packet", "av_bsf_receive_packet", "av_bsf_free"]),
            new("avformat-62.dll", 62, 0, 102, "avformat_version", ["avformat_alloc_output_context2", "avformat_new_stream", "avio_open",
                "avio_closep", "avformat_write_header", "av_interleaved_write_frame", "av_write_trailer", "avformat_free_context"])
        ];

        private static NativeRuntimeCheck VerifyCore(string executable)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(FFmpegResourceLocator.GetFFmpegDllDirectory()));
            if (!SamePath(executable, FFmpegResourceLocator.GetFFmpegExePath()) ||
                !SamePath(executable, Path.Combine(root, "ffmpeg.exe")))
            {
                return new(false, "runtime-host-path", root);
            }

            if (typeof(ffmpeg).Assembly.GetName().Version is not { Major: 8, Minor: 0, Build: 0, Revision: 1 })
            {
                return new(false, "runtime-binding", typeof(ffmpeg).Assembly.FullName);
            }

            foreach (var library in libraries)
            {
                var path = Path.Combine(root, library.Name);
                if (!File.Exists(path))
                {
                    return new(false, "runtime-library-missing", path);
                }
            }

            // AutoGen の未設定時の既定値は実行ファイルのディレクトリ。設定済みの別ランタイムは変更しない。
            if (!string.IsNullOrWhiteSpace(ffmpeg.RootPath) && !SamePath(ffmpeg.RootPath, root) &&
                (!SamePath(ffmpeg.RootPath, AppContext.BaseDirectory) ||
                libraries.Any(item => File.Exists(Path.Combine(ffmpeg.RootPath, item.Name)))))
            {
                return new(false, "runtime-other-root", ffmpeg.RootPath);
            }

            var loaded = InspectModules(root, requireAll: false);
            if (!loaded.Compatible)
            {
                return loaded;
            }

            FFmpegModule.EnsureInitialized(root);
            if (!FFmpegModule.IsAvailable())
            {
                return new(false, "runtime-host-unavailable", root);
            }

            loaded = InspectModules(root, requireAll: false);
            if (!loaded.Compatible)
            {
                return loaded;
            }

            // バージョン照会で AutoGen の遅延ロードを終え、構造体に触れる前に実ロード元と ABI を確定する。
            ffmpeg.RootPath = root;
            _ = ffmpeg.avcodec_version();
            _ = ffmpeg.avformat_version();
            loaded = InspectModules(root, requireAll: true);
            if (loaded.Compatible)
            {
                canQueryPixelFormats = loaded.CanQueryPixelFormats;
            }

            return loaded;
        }

        private static bool SamePath(string a, string b) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

        private static NativeRuntimeCheck InspectModules(string root, bool requireAll)
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var modules = process.Modules.Cast<ProcessModule>().ToArray();
            var versions = new List<string>();
            bool canQueryPixelFormats = false;
            NativeRuntimeCheck? failure = null;
            foreach (var library in libraries)
            {
                var loaded = modules.Where(m => library.Name.Equals(m.ModuleName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (loaded.Length == 0 && !requireAll)
                {
                    continue;
                }

                if (loaded.Length != 1 || !SamePath(loaded[0].FileName, Path.Combine(root, library.Name)))
                {
                    failure ??= new(false, "runtime-module-path", $"{library.Name}: {string.Join(", ", loaded.Select(m => m.FileName))}");
                    continue;
                }

                var module = loaded[0];
                if (!NativeLibrary.TryGetExport(module.BaseAddress, library.VersionExport, out nint address))
                {
                    failure ??= new(false, "runtime-export", $"{module.FileName}: {library.VersionExport}");
                    continue;
                }

                uint version = ((delegate* unmanaged[Cdecl]<uint>)address)();
                versions.Add($"{module.FileName}={version >> 16}.{(version >> 8) & 255}.{version & 255}");
                if (!SupportsAbi(library, version))
                {
                    failure ??= new(false, "runtime-abi", library.Name);
                    continue;
                }

                string? missing = FindMissingExport(library, symbol => NativeLibrary.TryGetExport(module.BaseAddress, symbol, out _));
                if (missing is not null)
                {
                    failure ??= new(false, "runtime-export", $"{module.FileName}: {missing}");
                }
                if (library.VersionExport == "avcodec_version")
                {
                    canQueryPixelFormats = NativeLibrary.TryGetExport(module.BaseAddress, "avcodec_get_supported_config", out _);
                }
            }

            string detail = string.Join(" | ", versions);
            if (failure is { } rejection)
            {
                return rejection with { Detail = $"{rejection.Detail} | {detail}" };
            }

            return new(true, "runtime-compatible", detail, canQueryPixelFormats);
        }

        internal static bool SupportsAbi(string library, uint version)
            => SupportsAbi(libraries.Single(item => item.Name == library), version);

        private static bool SupportsAbi(Library library, uint version)
            => version >> 16 == library.Major && (version & 0xffff) >= ((library.MinimumMinor << 8) | library.MinimumMicro);

        internal static string? FindMissingExport(string library, Func<string, bool> exported)
            => FindMissingExport(libraries.Single(item => item.Name == library), exported);

        private static string? FindMissingExport(Library library, Func<string, bool> exported)
            => library.Exports.FirstOrDefault(symbol => !exported(symbol));
    }
}
