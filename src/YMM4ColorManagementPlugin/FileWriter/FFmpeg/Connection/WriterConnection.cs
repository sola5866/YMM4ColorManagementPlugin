using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.FrameHandoff;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Connection
{
    internal sealed class WriterConnection(FFmpegVideoFileWriterPlugin plugin)
    {
        private readonly OptionalColorManagementFeature<Func<IVideoFileWriterPlugin, string, VideoInfo, IVideoFileWriter?>> outputFeature
            = new("writer-output", 1, "ymm4");
        private readonly OptionalColorManagementFeature<Func<string, object?>> colorTransform = new("color-transform", 2, "ymm4");

        private Func<ID3D11Device, int, int, string, object, object[]>? prepareColor;

        // プロジェクト出力への接続と色変換の接続は独立して解決する。
        internal void PrepareWriterFeatures()
        {
            outputFeature.Prepare();
            colorTransform.Prepare();
            if (Volatile.Read(ref prepareColor) is null && colorTransform.Current.Endpoint is { } capabilities)
            {
                Volatile.Write(ref prepareColor, capabilities("export-output") as
                    Func<ID3D11Device, int, int, string, object, object[]>);
            }
        }

        internal IVideoFileWriter CreateProjectOutputVideoFileWriter(string path, VideoInfo videoInfo,
            Func<ID3D11Device, object> readTransformInput)
        {
            ArgumentNullException.ThrowIfNull(readTransformInput);
            var options = plugin.CaptureOutput(path, videoInfo);
            if (!options.Configuration.VideoEnabled)
            {
                return new FfmpegWriterSession(options);
            }

            var feature = colorTransform.Current;
            if (Volatile.Read(ref prepareColor) is not { } prepare)
            {
                throw new NotSupportedException("writer-project-output-transform-unavailable: " +
                    (feature.Reason ?? "export-output-unsupported"));
            }

            return new FfmpegWriterSession(options, projectOutputTransform: (device, width, height, request) =>
                prepare(device, width, height, request, readTransformInput(device)));
        }

        internal (string Status, string? Reason) StandardSettingsStatus
        {
            get
            {
                var current = outputFeature.Current;
                return (current.Status, current.Reason);
            }
        }

        internal IVideoFileWriter CreateColorManagedVideoFileWriter(string path, VideoInfo info)
            => new FfmpegWriterSession(plugin.CaptureOutput(path, info));

        internal IVideoFileWriter CreateWriter(string path, VideoInfo videoInfo)
        {
            var connection = outputFeature.Current;
            if (connection.Endpoint?.Invoke(plugin, path, videoInfo) is { } connected)
            {
                return connected;
            }

            var options = plugin.CaptureOutput(path, videoInfo);
            if (!options.Configuration.VideoEnabled)
            {
                return new StandardAudioWriter(options);
            }

            if (connection.Status is "blocked" or "pending")
            {
                throw new InvalidOperationException(connection.Reason ?? "The color management Writer connection is not ready.");
            }

            return new StandardVideoWriter(options);
        }
    }
}
