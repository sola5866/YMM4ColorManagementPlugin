using System.Text.Json.Serialization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Contracts
{
    internal sealed record WriterInputVideoInfo(int Width, int Height, int FPS, int Hz)
    {
        internal WriterMedia ToMedia() => new(Width, Height, FPS, 1, Hz);
        internal void Validate() => ToMedia().Validate();
    }
    internal sealed record WriterVideoSize(int? Width, int? Height);
    internal sealed record WriterExplicitOutputColor(string ColorSpace, double? ReferenceWhiteNits, double? PeakNits)
    {
        // 従来のジョブでピークが null の場合は既定値を使う。継承を選んだ HDR ジョブは明示して区別する。
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool UseProjectPeak { get; init; }
    }
    internal sealed record WriterOutputMappingOptions(string Tone, string Gamut, bool Automatic, double? InputPeakNits, [property: JsonPropertyName("OutputPeakNits")] double? TargetPeakNits, double? KneeNits, double? ExposureEv, double? HighlightSaturationPercent, [property: JsonPropertyName("ClippingNits")] double? ClippingLuminanceNits, double? CompressionStartPercent)
    {
        internal static WriterOutputMappingOptions Capture(OutputMappingSettings value)
        {
            value.Validate();
            var tone = value.Tone;
            bool mobius = tone.Method == "mobius", auto = mobius ? tone.Mobius.Automatic : tone.Clip.Automatic;
            return new(tone.Method, value.Gamut.Method, auto, mobius ? tone.Mobius.InputPeakNits : null, mobius && !auto ? tone.Mobius.TargetPeakNits : null, mobius && !auto ? tone.Mobius.Knee : null, mobius && !auto ? tone.Mobius.ExposureEv : null, mobius && !auto ? tone.Mobius.HighlightSaturation : null, !mobius && !auto ? tone.Clip.ClippingLuminanceNits : null, value.Gamut.Method == "luminance-soft" ? value.Gamut.SoftCompression.StartPercent : null);
        }
        internal OutputMappingSettings ToConfiguration()
        {
            if (Tone is not "clip" and not "mobius" || Gamut is not "clip" and not "luminance-soft"
                || Tone == "mobius" && InputPeakNits is null || Tone == "clip" && !Automatic && ClippingLuminanceNits is null
                || Gamut == "luminance-soft" && CompressionStartPercent is null)
            {
                throw new FormatException("Missing selected output mapping parameters.");
            }

            var result = new OutputMappingSettings
            {
                Tone = new()
                {
                    Method = Tone,
                    Clip = new() { Automatic = Automatic, ClippingLuminanceNits = ClippingLuminanceNits ?? 100 },
                    Mobius = new()
                    {
                        Automatic = Automatic,
                        InputPeakNits = InputPeakNits ?? 1000,
                        TargetPeakNits = TargetPeakNits,
                        Knee = KneeNits,
                        ExposureEv = ExposureEv,
                        HighlightSaturation = HighlightSaturationPercent
                    }
                },
                Gamut = new() { Method = Gamut, SoftCompression = new() { StartPercent = CompressionStartPercent ?? SoftCompressionSettings.DefaultStartPercent } }
            };
            result.Validate();
            return result;
        }
    }
    internal sealed record WriterVideoExecutionOptions(string Encoder, string RateControl, string Speed, double? Quality, long? Bitrate, long? MaximumBitrate, long? VbvBufferBits, int? GopFrames, int? BFrames, int BitDepth, string PixelFormat, string Range, WriterVideoSize? Resolution, RationalFrameRate? FrameRate, WriterExplicitOutputColor? Color, WriterOutputMappingOptions Mapping, HdrMetadata Metadata, string AdditionalArguments);
    internal sealed record WriterAudioExecutionOptions(string Codec, string RateControl, int Channels, int SampleRate, string SampleFormat, int? CompressionLevel, string Dither, int? Bitrate, string AdditionalArguments);

    // ファクトリーとジョブが受け取る実行条件。画面の入力文字列、履歴、プリセット、バージョン、実行ファイルの識別情報は含めない。
    internal sealed record FFmpegWriterExecutionOptions(string FfmpegPath, string Container, WriterVideoExecutionOptions? Video, WriterAudioExecutionOptions? Audio, string AdditionalContainerArguments)
    {
        internal static FFmpegWriterExecutionOptions Capture(WriterConfiguration configuration)
        {
            configuration.Validate();
            WriterConfigurationValidator.ValidateCombination(configuration);
            var c = configuration.Effective();
            bool bitrate = EncoderControl.IsBitrate(c);
            bool hdr = c.OutputColorSpace.StartsWith("hdr-", StringComparison.Ordinal);
            var color = c.UseProjectOutput ? null : new WriterExplicitOutputColor(c.OutputColorSpace, c.ReferenceWhiteNits, hdr ? c.TargetPeakNits : null)
            {
                UseProjectPeak = hdr && c.TargetPeakNits is null
            };
            return new(c.FfmpegPath, c.Container, c.VideoEnabled ? new(WriterEncoderHistory.Key(c), EncoderControl.Mode(c), EncoderControl.Speed(c), bitrate ? null : c.Crf, bitrate ? c.VideoBitrate : null, EncoderControl.Mode(c) == "vbr" ? c.MaximumVideoBitrate : null, EncoderControl.Mode(c) is "vbr" or "cbr" ? c.VbvBufferBits : null, c.GopFrames, c.BFrames, c.BitDepth, c.PixelFormat, c.Range, c.UseProjectResolution ? null : new(c.OutputWidth, c.OutputHeight), c.ExplicitOutputFrameRate, color, WriterOutputMappingOptions.Capture(c.OutputMapping), c.Metadata, c.VideoOptions) : null,
                c.AudioEnabled ? new(c.AudioCodec, c.AudioRateControl, c.AudioChannels, c.AudioSampleRate, c.AudioSampleFormat, c.AudioCodec == "flac" ? c.AudioCompressionLevel : null, c.AudioDither, c.AudioCodec is "aac" or "opus" ? c.AudioBitrate : null, c.AudioOptions) : null, c.ContainerOptions);
        }
        internal WriterConfiguration CreateConfiguration(WriterInputVideoInfo input)
        {
            input.Validate();
            if (string.IsNullOrWhiteSpace(FfmpegPath) || !Path.IsPathFullyQualified(FfmpegPath) || Video is null && Audio is null || AdditionalContainerArguments is null)
            {
                throw new FormatException("Missing writer execution options.");
            }

            var c = new WriterConfiguration { FfmpegPath = FfmpegPath, Container = Container, VideoEnabled = Video is not null, AudioEnabled = Audio is not null, ContainerOptions = AdditionalContainerArguments };
            if (Video is { } v)
            {
                var key = v.Encoder?.Split('/') ?? [];
                if (key.Length is not 2 and not 3 || key.Length == 3 && (key[0] != "software" || key[1] != "av1" || key[2] != "libaom-av1") || v.Mapping is null || v.Metadata is null || v.AdditionalArguments is null)
                {
                    throw new FormatException("Invalid selected video execution options.");
                }

                bool bitrate = v.RateControl is "abr" or "vbr" or "cbr";
                if (bitrate && v.Bitrate is null || !bitrate && v.Quality is null || v.RateControl == "vbr" && v.MaximumBitrate is null)
                {
                    throw new FormatException("Missing selected rate control parameters.");
                }

                var size = v.Resolution;
                c = WriterEncoderHistory.Select(c, key[0], key[1], key.Length == 3 ? key[2] : null) with
                {
                    RateControl = v.RateControl,
                    Speed = v.Speed,
                    Crf = v.Quality ?? 18,
                    VideoBitrate = v.Bitrate ?? 20000000,
                    MaximumVideoBitrate = v.MaximumBitrate ?? 40000000,
                    VbvBufferBits = v.VbvBufferBits,
                    GopFrames = v.GopFrames,
                    BFrames = v.BFrames,
                    BitDepth = v.BitDepth,
                    PixelFormat = v.PixelFormat,
                    Range = v.Range,
                    UseProjectResolution = size is null,
                    OutputWidth = size is null ? input.Width : size.Width,
                    OutputHeight = size is null ? input.Height : size.Height,
                    UseProjectFrameRate = v.FrameRate is null,
                    OutputFpsNumerator = v.FrameRate?.Numerator ?? input.FPS,
                    OutputFpsDenominator = v.FrameRate?.Denominator ?? 1,
                    UseProjectOutput = v.Color is null,
                    OutputColorSpace = v.Color?.ColorSpace ?? "sdr-bt709",
                    ReferenceWhiteNits = v.Color is { } color ? color.ReferenceWhiteNits : WriterConfiguration.DefaultReferenceWhiteNits,
                    TargetPeakNits = v.Color?.UseProjectPeak == true ? null : v.Color?.PeakNits ?? WriterConfiguration.DefaultTargetPeakNits,
                    OutputMapping = v.Mapping.ToConfiguration(),
                    Metadata = v.Metadata,
                    MetadataValues = v.Metadata,
                    VideoOptions = v.AdditionalArguments
                };
            }
            if (Audio is { } a)
            {
                if (a.AdditionalArguments is null || a.Codec is "aac" or "opus" && a.Bitrate is null || a.Codec == "flac" && a.CompressionLevel is null)
                {
                    throw new FormatException("Missing selected audio execution options.");
                }

                c = c with
                {
                    AudioCodec = a.Codec,
                    AudioRateControl = a.RateControl,
                    AudioChannels = a.Channels,
                    AudioSampleRate = a.SampleRate,
                    AudioSampleFormat = a.SampleFormat,
                    AudioCompressionLevel = a.CompressionLevel ?? 5,
                    AudioDither = a.Dither,
                    AudioBitrate = a.Bitrate ?? 192000,
                    AudioOptions = a.AdditionalArguments
                };
            }
            c.Validate();
            WriterConfigurationValidator.ValidateCombination(c);
            return c;
        }
    }
    /// <summary>パスの解決やコマンドの正規化で失われる指定を、今回のジョブだけに保持します。</summary>
    [Flags]
    internal enum WriterExecutionOrigin
    {
        Unknown = 0,
        DefaultExecutable = 1,
        ExplicitExecutable = 2,
        CommandOnly = 4,
        AdditionalArguments = 8,
        ExternalJob = 16
    }

    internal sealed class WriterFactoryOptions
    {
        internal string OutputPath
        {
            get;
        }
        internal WriterInputVideoInfo Input
        {
            get;
        }
        internal FFmpegWriterExecutionOptions Options
        {
            get;
        }
        internal WriterConfiguration Configuration
        {
            get;
        }
        internal WriterMedia Media
        {
            get;
        }
        internal ResolvedAudioEncodingPlan? AudioPlan
        {
            get;
        }
        internal string OperationId { get; } = Guid.NewGuid().ToString("N");
        internal WriterExecutionOrigin Origin { get; }
        internal WriterFactoryOptions(FFmpegWriterJob job)
            : this(job.OutputPath, job.Input, job.Options, WriterExecutionOrigin.ExternalJob) { }

        internal WriterFactoryOptions(string outputPath, WriterInputVideoInfo input, FFmpegWriterExecutionOptions options,
            WriterExecutionOrigin origin = WriterExecutionOrigin.Unknown)
        {
            if (string.IsNullOrWhiteSpace(outputPath) || !Path.IsPathFullyQualified(outputPath))
            {
                throw new FormatException("Writer output path must be absolute.");
            }

            OutputPath = Path.GetFullPath(outputPath);
            Origin = origin;
            Input = input ?? throw new FormatException("Missing writer input.");
            Options = options ?? throw new FormatException("Missing writer options.");
            Configuration = Options.CreateConfiguration(Input);
            Media = Input.ToMedia();
            AudioPlan = Configuration.AudioEnabled ? AudioEncodingPlanResolver.Resolve(Configuration, Media) : null;
        }
    }
}
