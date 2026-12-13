using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Encoding.Preflight
{
    internal static class FfmpegBinaryProbe
    {
        internal static void RequireFormat(ResolvedEncodingPlan plan, SettingsCache? settings = null, CancellationToken cancellation = default)
        {
            var configuration = plan.Configuration;
            string? audioEncoder = configuration.AudioEnabled ? AudioControl.Encoder(configuration) : null;
            RequireSelected(configuration.FfmpegPath, plan.Encoder, plan.OutputTarget, audioEncoder, plan.InputPixelFormat, settings, cancellation);
        }

        internal static void RequireSelected(string path, string? videoEncoder, ResolvedOutputTarget target, string? audioEncoder,
            string? inputPixelFormat = null, SettingsCache? settings = null, CancellationToken cancellation = default)
        {
            string muxer = target.Container.Muxer;
            // 出力開始では設定画面の照会結果を使わず、その時点の実行ファイルを照会する。
            var snapshot = settings is null
                ? InspectCapabilities(path, videoEncoder, muxer, audioEncoder, cancellation)
                : settings.Get(path, videoEncoder, muxer, audioEncoder);
            FfmpegCapabilityPolicy.RequireSelected(snapshot, videoEncoder, target, inputPixelFormat, audioEncoder);
        }

        internal static FfmpegCapabilitySnapshot InspectCapabilities(string path, string? videoEncoder, string muxer, string? audioEncoder,
            CancellationToken cancellation = default)
        {
            using var executable = OpenExecutable(path);
            using (var process = new FfmpegProcess(path, ["-version"], cancellation))
            {
                process.Complete();
                cancellation.ThrowIfCancellationRequested();
                if (!process.ErrorTail.Split('\n').Any(line => line.StartsWith("ffmpeg version ", StringComparison.Ordinal)))
                {
                    throw new IOException("The selected executable is not FFmpeg.");
                }
            }

            using var group = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            async Task<string> CaptureHelp(string kind, string? name)
            {
                if (name is null)
                {
                    return "";
                }

                try
                {
                    using var process = new FfmpegProcess(path, ["-hide_banner", "-h", kind + "=" + name], group.Token);
                    await process.CompleteAsync().ConfigureAwait(false);
                    return process.ErrorTail;
                }
                catch
                {
                    // 未対応の判定には正常終了したヘルプだけを使う。起動・終了確認の失敗時は他の照会も止める。
                    group.Cancel();
                    throw;
                }
            }

            // 全照会の Dispose が済むまで実行ファイルを保持し、失敗した照会の例外を取消より優先する。
            var queries = Task.WhenAll(CaptureHelp("encoder", videoEncoder), CaptureHelp("encoder", audioEncoder), CaptureHelp("muxer", muxer));
            string[] results;
            try
            {
                results = queries.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                cancellation.ThrowIfCancellationRequested();
                throw;
            }

            cancellation.ThrowIfCancellationRequested();
            var video = results[0];
            var audio = results[1];
            var muxerHelp = results[2];
            var pixels = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
            if (videoEncoder is not null && video.Contains("Encoder " + videoEncoder + " ", StringComparison.Ordinal))
            {
                const string prefix = "Supported pixel formats:";
                var line = video.Split('\n').Select(line => line.TrimStart()).FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
                if (line is not null)
                {
                    var values = line[prefix.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
                    if (values.Count > 0)
                    {
                        pixels.Add(videoEncoder, values);
                    }
                }
            }

            var audioEncoders = new HashSet<string>(StringComparer.Ordinal);
            if (audioEncoder is not null && audio.Contains("Encoder " + audioEncoder + " ", StringComparison.Ordinal))
            {
                audioEncoders.Add(audioEncoder);
            }

            var muxers = new HashSet<string>(StringComparer.Ordinal);
            if (muxerHelp.Contains("Muxer " + muxer + " ", StringComparison.Ordinal))
            {
                muxers.Add(muxer);
            }

            return new(pixels, audioEncoders, muxers);
        }

        // 出力の所有者はこのハンドルを終了まで保持し、照会と実行で同じ exe を使う。
        internal static SafeFileHandle OpenExecutable(string path)
        {
            if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            {
                throw new FileNotFoundException("Select an existing absolute FFmpeg path.");
            }

            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal readonly record struct FileIdentity(ulong VolumeSerialNumber, ulong IdLow, ulong IdHigh);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(
            SafeFileHandle file, int informationClass, out FileIdentity information, uint size);

        internal readonly record struct FileRevision(string Path, long? Length, DateTime? CreatedUtc, DateTime? ModifiedUtc, FileIdentity? Identity)
        {
            internal static FileRevision Read(string path)
            {
                var file = new FileInfo(path);
                try
                {
                    using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    const int fileIdInfo = 18;
                    const uint fileIdInfoSize = 24;
                    FileIdentity? identity = GetFileInformationByHandleEx(handle, fileIdInfo, out var observed, fileIdInfoSize)
                        ? observed : null;
                    return new(file.FullName, RandomAccess.GetLength(handle), File.GetCreationTimeUtc(handle),
                        File.GetLastWriteTimeUtc(handle), identity);
                }
                catch (FileNotFoundException) { return new(file.FullName, null, null, null, null); }
                catch (DirectoryNotFoundException) { return new(file.FullName, null, null, null, null); }
            }
        }

        // 設定画面ごとに、現在の exe と選択された照会条件の結果を保持する。
        internal sealed class SettingsCache
        {
            private FileRevision? revision;
            private readonly Dictionary<(string? Video, string Muxer, string? Audio), FfmpegCapabilitySnapshot> results = [];

            internal FfmpegCapabilitySnapshot Get(string path, string? videoEncoder, string muxer, string? audioEncoder)
            {
                var current = FileRevision.Read(path);
                if (revision != current)
                {
                    results.Clear();
                    revision = current;
                }
                var selection = (videoEncoder, muxer, audioEncoder);
                if (!results.TryGetValue(selection, out var result))
                {
                    result = InspectCapabilities(path, videoEncoder, muxer, audioEncoder);
                    if (FileRevision.Read(path) != current)
                    {
                        throw new IOException("FFmpeg changed during the capability check. Refresh the selected file.");
                    }

                    results.Add(selection, result);
                }
                return result;
            }
        }
    }
}
