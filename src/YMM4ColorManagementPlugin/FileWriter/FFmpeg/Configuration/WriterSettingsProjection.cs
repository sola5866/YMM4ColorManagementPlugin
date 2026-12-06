namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    /// <summary>保存用の選択値と履歴を分けて扱い、読み込み時に書き出し設定を検証して復元します。</summary>
    internal static class WriterSettingsProjection
    {
        internal static FFmpegWriterOptions Capture(WriterConfiguration c) => new()
        {
            FfmpegPath = c.FfmpegPath,
            Container = c.Container,
            VideoEnabled = c.VideoEnabled,
            AudioEnabled = c.AudioEnabled,
            VideoEncoder = WriterEncoderHistory.Key(c),
            AudioEncoder = c.AudioCodec,
            Range = c.Range,
            Resolution = new(c.UseProjectResolution ? "Project" : "Explicit", c.OutputWidth, c.OutputHeight),
            FrameRate = new(c.UseProjectFrameRate ? "Project" : "Explicit", c.OutputFpsNumerator, c.OutputFpsDenominator),
            Color = new(c.UseProjectOutput ? "Project" : "Explicit", c.OutputColorSpace, c.ReferenceWhiteNits, c.TargetPeakNits),
            OutputMapping = c.OutputMapping,
            HdrMetadata = WriterHdrMetadataSettings.Capture(c),
            Commands = new(c.CommandOnly ? "Commands" : "Gui", c.CommandOnly ? c.VideoCommand : "", c.CommandOnly ? c.AudioCommand : ""),
            AdditionalVideoArguments = c.VideoOptions,
            AdditionalContainerArguments = c.ContainerOptions,
        };
        internal static WriterConfiguration Restore(FFmpegWriterOptions o, WriterVideoHistory video, WriterAudioHistoryValues audio)
        {
            if (o is null || o.Resolution is null || o.FrameRate is null || o.Color is null || o.Commands is null || o.HdrMetadata is null || o.OutputMapping is null)
            {
                throw new FormatException("Missing writer options.");
            }

            if (o.Resolution.Mode is not "Project" and not "Explicit" || o.FrameRate.Mode is not "Project" and not "Explicit" || o.Color.Mode is not "Project" and not "Explicit" || o.Commands.Mode is not "Gui" and not "Commands")
            {
                throw new FormatException("Invalid writer selection mode.");
            }

            if (o.FfmpegPath is null || o.AdditionalVideoArguments is null || o.AdditionalContainerArguments is null || o.Commands.Video is null || o.Commands.Audio is null)
            {
                throw new FormatException("Missing writer text.");
            }

            WriterConfigurationValidator.ValidateGeometry(o.Resolution.Width, o.Resolution.Height, o.FrameRate.Numerator, o.FrameRate.Denominator);
            if (!WriterFormatCatalog.Ranges.Contains(o.Range))
            {
                throw new FormatException("Invalid color range.");
            }

            if (o.Color.SchemaVersion != 1)
            {
                throw new FormatException("Unsupported writer color settings version.");
            }

            var colorProfile = o.Color.ColorSpace;
            WriterConfigurationValidator.ValidateOutputLuminance(o.Color.ReferenceWhiteNits, o.Color.PeakLuminanceNits);

            o.OutputMapping.Validate();
            var key = o.VideoEncoder?.Split('/') ?? [];
            if (key.Length is not 2 and not 3 || key.Length == 3 && (key[0] != "software" || key[1] != "av1" || key[2] != "libaom-av1"))
            {
                throw new FormatException("Invalid video encoder key.");
            }

            if (o.AudioEncoder is not "aac" and not "opus" and not "flac" and not "pcm")
            {
                throw new FormatException("Invalid audio encoder key.");
            }

            o.HdrMetadata.Validate();
            var c = new WriterConfiguration
            {
                FfmpegPath = o.FfmpegPath,
                Container = o.Container,
                VideoEnabled = o.VideoEnabled,
                AudioEnabled = o.AudioEnabled,
                UseProjectResolution = o.Resolution.Mode == "Project",
                OutputWidth = o.Resolution.Width,
                OutputHeight = o.Resolution.Height,
                UseProjectFrameRate = o.FrameRate.Mode == "Project",
                OutputFpsNumerator = o.FrameRate.Numerator,
                OutputFpsDenominator = o.FrameRate.Denominator,
                UseProjectOutput = o.Color.Mode == "Project",
                OutputColorSpace = colorProfile,
                ReferenceWhiteNits = o.Color.ReferenceWhiteNits,
                TargetPeakNits = o.Color.PeakLuminanceNits,
                Range = o.Range,
                OutputMapping = o.OutputMapping,
                CommandOnly = o.Commands.Mode == "Commands",
                VideoCommand = o.Commands.Mode == "Commands" ? o.Commands.Video : "",
                AudioCommand = o.Commands.Mode == "Commands" ? o.Commands.Audio : "",
                VideoOptions = o.AdditionalVideoArguments,
                ContainerOptions = o.AdditionalContainerArguments,
                Metadata = o.HdrMetadata.Applied,
                MetadataValues = o.HdrMetadata.Values,
                MetadataInput = o.HdrMetadata.Input,
            };
            c = WriterEncoderHistory.Restore(video, c, key[0], key[1], av1Encoder: key.Length == 3 ? key[2] : null);
            c = WriterAudioHistory.Restore(audio, c, o.AudioEncoder);
            _ = EncodingPlanResolver.ResolveEncoder(c, WriterFormatCatalog.Codec(c.Codec));
            c.Validate();
            WriterConfigurationValidator.ValidateCombination(c);
            return c;
        }
        internal static FFmpegWriterOptions Copy(FFmpegWriterOptions o) => o with
        {
            OutputMapping = o.OutputMapping with
            {
                Input = new(o.OutputMapping.Input, StringComparer.Ordinal)
            },
            HdrMetadata = o.HdrMetadata with
            {
                Mastering = o.HdrMetadata.Mastering with
                {
                    Input = o.HdrMetadata.Mastering.Input is { } m ? new(m, StringComparer.Ordinal) : null
                },
                ContentLight = o.HdrMetadata.ContentLight with
                {
                    Input = o.HdrMetadata.ContentLight.Input is { } l ? new(l, StringComparer.Ordinal) : null
                },
            },
        };
    }
}
