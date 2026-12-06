using System.Text.Json;
using System.Text.Json.Serialization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    internal sealed record WriterConfiguration
    {
        public string FfmpegPath { get; init; } = "";
        public string Container { get; init; } = "mp4";
        public string Codec { get; init; } = "libx264";
        public bool VideoEnabled { get; init; } = true;
        public bool UseProjectResolution { get; init; } = true;
        // カスタム解像度の空欄は、幅・高さごとにプロジェクトから補う。
        public int? OutputWidth { get; init; } = 1920;
        public int? OutputHeight { get; init; } = 1080;
        public int BitDepth { get; init; } = 8;
        public string PixelFormat { get; init; } = "yuv420";
        public string Range { get; init; } = "limited";
        public string EncodingMode { get; init; } = "software";
        public string HardwareEncoder { get; init; } = "";
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Av1SoftwareEncoder
        {
            get; init;
        }
        public bool UseProjectFrameRate { get; init; } = true;
        public int? OutputFpsNumerator { get; init; } = 30;
        public int? OutputFpsDenominator { get; init; } = 1;
        public bool UseProjectOutput { get; init; } = true;
        public string OutputColorSpace { get; init; } = "sdr-bt709";
        internal const double DefaultReferenceWhiteNits = 100;
        internal const double DefaultTargetPeakNits = 1000;
        // 空欄の設定は、書き出し対象のシーンで確定した輝度を使う。
        public double? ReferenceWhiteNits { get; init; } = DefaultReferenceWhiteNits;
        public double? TargetPeakNits { get; init; } = DefaultTargetPeakNits;
        public OutputMappingSettings OutputMapping { get; init; } = new();
        public bool UseBitrate => EncoderControl.IsBitrate(this);
        public string RateControl { get; init; } = "";
        internal const long DefaultVideoBitrate = 20000000;
        internal const long DefaultMaximumVideoBitrate = 40000000;
        internal const int DefaultAudioCompressionLevel = 5;
        public long MaximumVideoBitrate { get; init; } = DefaultMaximumVideoBitrate;
        public long? VbvBufferBits
        {
            get; init;
        }
        public int? GopFrames
        {
            get; init;
        }
        public int? BFrames
        {
            get; init;
        }
        public double Crf { get; init; } = 18;
        public long VideoBitrate { get; init; } = DefaultVideoBitrate;
        public string Speed { get; init; } = "";
        public bool AudioEnabled { get; init; } = true;
        public int AudioBitrate { get; init; } = 192000;
        public string AudioCodec { get; init; } = "aac";
        public string AudioRateControl { get; init; } = "abr";
        public int AudioChannels { get; init; } = 2;
        public int AudioSampleRate
        {
            get; init;
        }
        public string AudioSampleFormat { get; init; } = "f32";
        public int AudioCompressionLevel { get; init; } = DefaultAudioCompressionLevel;
        public string AudioDither { get; init; } = "auto";
        public string VideoOptions { get; init; } = "";
        public string AudioOptions { get; init; } = "";
        public string ContainerOptions { get; init; } = "";
        public bool CommandOnly
        {
            get; init;
        }
        public string VideoCommand { get; init; } = "";
        public string AudioCommand { get; init; } = "";
        public HdrMetadata Metadata { get; init; } = new();
        // 無効な項目の値はプリセットに保持し、エンコーダーに渡す設定からは外す。
        public HdrMetadata MetadataValues { get; init; } = new();
        public MetadataInputState? MetadataInput
        {
            get; init;
        }

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            PropertyNameCaseInsensitive = false,
            RespectNullableAnnotations = true,
        };

        internal bool HasSameEffectiveValues(WriterConfiguration other) => JsonSerializer.Serialize(Effective(), JsonOptions) == JsonSerializer.Serialize(other.Effective(), JsonOptions);

        // 片方が空欄なら手動の比は成立しないため、実行側でプロジェクトの比を使う。
        internal RationalFrameRate? ExplicitOutputFrameRate
            => !UseProjectFrameRate && OutputFpsNumerator is int numerator && OutputFpsDenominator is int denominator
                ? new RationalFrameRate(numerator, denominator) : null;

        // ジョブとキャッシュには今回選択された出力条件だけを渡す。
        internal WriterConfiguration Effective()
        {
            var audio = AudioControl.Effective(this);
            if (!VideoEnabled)
            {
                return new()
                {
                    VideoEnabled = false,
                    AudioEnabled = AudioEnabled,
                    AudioBitrate = audio.AudioBitrate,
                    AudioOptions = audio.AudioOptions,
                    Container = Container,
                    ContainerOptions = ContainerOptions,
                    FfmpegPath = FfmpegPath,
                    AudioCodec = audio.AudioCodec,
                    AudioRateControl = audio.AudioRateControl,
                    AudioChannels = audio.AudioChannels,
                    AudioSampleRate = audio.AudioSampleRate,
                    AudioSampleFormat = audio.AudioSampleFormat,
                    AudioCompressionLevel = audio.AudioCompressionLevel,
                    AudioDither = audio.AudioDither
                };
            }

            return audio with
            {
                OutputMapping = OutputMapping.Effective(),
                RateControl = EncoderControl.Mode(this),
                Speed = EncoderControl.Speed(this),
                Av1SoftwareEncoder = Codec == "av1" && EncodingMode == "software" ? Av1SoftwareEncoder : null,
                Crf = EncoderControl.IsBitrate(this) ? 18 : Crf,
                VideoBitrate = EncoderControl.IsBitrate(this) ? VideoBitrate : DefaultVideoBitrate,
                MaximumVideoBitrate = EncoderControl.Mode(this) == "vbr" ? MaximumVideoBitrate : DefaultMaximumVideoBitrate,
                VbvBufferBits = EncoderControl.Mode(this) is "vbr" or "cbr" ? VbvBufferBits ?? checked(VideoBitrate * 2) : null,
                MetadataValues = Metadata,
                MetadataInput = null,
                VideoCommand = "",
                AudioCommand = "",
                CommandOnly = false,
                OutputWidth = UseProjectResolution ? 1920 : OutputWidth,
                OutputHeight = UseProjectResolution ? 1080 : OutputHeight,
                OutputFpsNumerator = UseProjectFrameRate ? 30 : OutputFpsNumerator,
                OutputFpsDenominator = UseProjectFrameRate ? 1 : OutputFpsDenominator,
            };
        }

    }
}
