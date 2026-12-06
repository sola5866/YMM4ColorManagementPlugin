using System.Text.Json;
namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Contracts
{
    /// <summary>一回分の外部ジョブです。出力パスと入力条件がホストの要求と一致する場合だけ受け付けます。</summary>
    internal sealed record FFmpegWriterJob(string OutputPath, WriterInputVideoInfo Input, FFmpegWriterExecutionOptions Options)
    {
        internal const string Argument = "--ffmpeg-writer-job";
        private static readonly JsonSerializerOptions Json = new(WriterConfiguration.JsonOptions) { RespectRequiredConstructorParameters = true };
        internal static FFmpegWriterJob Parse(byte[] bytes, string outputPath, WriterInputVideoInfo input)
        {
            if (bytes.Length > 1024 * 1024)
            {
                throw new FormatException("Writer job is too large.");
            }

            FFmpegWriterJob value;
            try
            {
                value = JsonSerializer.Deserialize<FFmpegWriterJob>(bytes, Json) ?? throw new FormatException("Empty writer job.");
            }
            catch (JsonException e) { throw new FormatException("Invalid writer job JSON.", e); }
            var factory = new WriterFactoryOptions(value.OutputPath, value.Input, value.Options);
            if (!Path.IsPathFullyQualified(outputPath) || !string.Equals(factory.OutputPath, Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase) || factory.Input != input)
            {
                throw new FormatException("Writer job output path or input does not match the host request.");
            }

            return value;
        }
        internal static FFmpegWriterJob Read(string path, string outputPath, WriterInputVideoInfo input)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                throw new FormatException("Writer job path must be absolute.");
            }

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 1024 * 1024)
            {
                throw new FormatException("Writer job is too large.");
            }

            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            return Parse(bytes, outputPath, input);
        }
        internal static FFmpegWriterJob? ReadCommandLine(string[] arguments, string outputPath, WriterInputVideoInfo input)
        {
            string? path = null;
            for (int i = 0; i < arguments.Length; i++)
            {
                if (arguments[i] == Argument)
                {
                    if (path is not null || ++i >= arguments.Length || arguments[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new FormatException("Specify one absolute --ffmpeg-writer-job path.");
                    }

                    path = arguments[i];
                }
            }

            return path is null ? null : Read(path, outputPath, input);
        }
    }
}
