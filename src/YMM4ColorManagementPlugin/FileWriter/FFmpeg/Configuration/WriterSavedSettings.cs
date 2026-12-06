namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    // この値は SettingsBase が管理し、書き出しの実行には別途組み立てた WriterConfiguration を使う。
    internal sealed record FFmpegWriterOptions
    {
        public string FfmpegPath { get; init; } = "";
        public string Container { get; init; } = "mp4";
        public bool VideoEnabled { get; init; } = true;
        public bool AudioEnabled { get; init; } = true;
        public string VideoEncoder { get; init; } = "software/libx264";
        public string AudioEncoder { get; init; } = "aac";
        public VideoResolutionOptions Resolution { get; init; } = new();
        public VideoFrameRateOptions FrameRate { get; init; } = new();
        public string Range { get; init; } = "limited";
        public OutputColorOptions Color { get; init; } = new();
        public OutputMappingSettings OutputMapping { get; init; } = new();
        public WriterHdrMetadataSettings HdrMetadata { get; init; } = new();
        public WriterCommandOptions Commands { get; init; } = new();
        public string AdditionalVideoArguments { get; init; } = "";
        public string AdditionalContainerArguments { get; init; } = "";
    }
    internal sealed record VideoResolutionOptions(string Mode = "Project",
        [property: Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)] int? Width = 1920,
        [property: Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)] int? Height = 1080)
    {
        [Newtonsoft.Json.JsonConstructor]
        public VideoResolutionOptions() : this("Project", 1920, 1080) { }
    }
    internal sealed record VideoFrameRateOptions(string Mode = "Project",
        [property: Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)] int? Numerator = 30,
        [property: Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)] int? Denominator = 1)
    {
        [Newtonsoft.Json.JsonConstructor]
        public VideoFrameRateOptions() : this("Project", 30, 1) { }
    }
    internal sealed record OutputColorOptions
    {
        public int SchemaVersion { get; init; } = 1;
        public string Mode { get; init; } = "Project";
        public string GamutId { get; init; } = "bt709-d65";
        public string TransferId { get; init; } = "gamma-2.4";
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
        public double? ReferenceWhiteNits { get; init; } = WriterConfiguration.DefaultReferenceWhiteNits;
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
        public double? PeakLuminanceNits { get; init; } = WriterConfiguration.DefaultTargetPeakNits;

        [Newtonsoft.Json.JsonIgnore]
        [System.Text.Json.Serialization.JsonIgnore]
        public string ColorSpace => Planning.Catalog.DeliveryProfileCatalog.Find(GamutId, TransferId)?.Token
            ?? throw new FormatException("Unsupported output gamut and transfer combination.");

        [Newtonsoft.Json.JsonConstructor]
        public OutputColorOptions()
        {
        }

        internal OutputColorOptions(string mode, string profile, double? referenceWhiteNits, double? peakLuminanceNits)
        {
            var delivery = Planning.Catalog.DeliveryProfileCatalog.Items.Single(item => item.Token == profile);
            Mode = mode;
            GamutId = delivery.GamutId;
            TransferId = delivery.TransferId;
            ReferenceWhiteNits = referenceWhiteNits;
            PeakLuminanceNits = peakLuminanceNits;
        }
    }
    internal sealed record WriterCommandOptions(string Mode = "Gui", string Video = "", string Audio = "")
    {
        [Newtonsoft.Json.JsonConstructor]
        public WriterCommandOptions() : this("Gui", "", "") { }
    }
    internal sealed record RateControlSettings(double? Quality = null, long Bitrate = WriterConfiguration.DefaultVideoBitrate, long MaximumBitrate = WriterConfiguration.DefaultMaximumVideoBitrate, long? VbvBufferBits = null, long? RememberedVbvBufferBits = null)
    {
        [Newtonsoft.Json.JsonConstructor]
        public RateControlSettings() : this(null, WriterConfiguration.DefaultVideoBitrate, WriterConfiguration.DefaultMaximumVideoBitrate, null, null) { }
    }
    internal sealed record VideoEncoderSettings(string RateControl = "", string Speed = "", int? GopFrames = null, int? BFrames = null, int BitDepth = 8, string PixelFormat = "yuv420", Dictionary<string, RateControlSettings> Modes = null!)
    {
        [Newtonsoft.Json.JsonConstructor]
        public VideoEncoderSettings() : this("", "", null, null, 8, "yuv420", new()) { }
    }
    internal sealed record AudioEncoderSettings(string RateControl = "", int Channels = 2, int SampleRate = 0, string SampleFormat = "", int CompressionLevel = WriterConfiguration.DefaultAudioCompressionLevel, string Dither = "auto", string AdditionalArguments = "", Dictionary<string, int> Bitrates = null!)
    {
        [Newtonsoft.Json.JsonConstructor]
        public AudioEncoderSettings() : this("", 2, 0, "", WriterConfiguration.DefaultAudioCompressionLevel, "auto", "", new()) { }
    }
    internal sealed record WriterMasteringMetadataSettings(bool Enabled = false, MasteringDisplay? Values = null, Dictionary<string, string>? Input = null);
    internal sealed record WriterContentLightValues(int MaxCll, int MaxFall);
    internal sealed record WriterContentLightMetadataSettings(bool Enabled = false, WriterContentLightValues? Values = null, Dictionary<string, string>? Input = null);
    internal sealed record WriterHdrMetadataSettings
    {
        public WriterMasteringMetadataSettings Mastering { get; init; } = new();
        public WriterContentLightMetadataSettings ContentLight { get; init; } = new();
        internal static WriterHdrMetadataSettings Capture(WriterConfiguration c) => new()
        {
            Mastering = new(c.Metadata.Mastering is not null, c.MetadataValues.Mastering ?? c.Metadata.Mastering,
                c.MetadataInput?.Fields.Where(p => p.Key is not "MaxCll" and not "MaxFall").ToDictionary()),
            ContentLight = new(c.Metadata.MaxCll is not null, (c.MetadataValues.MaxCll ?? c.Metadata.MaxCll) is { } cll ? new(cll, (c.MetadataValues.MaxFall ?? c.Metadata.MaxFall)!.Value) : null,
                c.MetadataInput?.Fields.Where(p => p.Key is "MaxCll" or "MaxFall").ToDictionary()),
        };
        internal HdrMetadata Values => new(Mastering.Values, ContentLight.Values?.MaxCll, ContentLight.Values?.MaxFall);
        internal HdrMetadata Applied => new(Mastering.Enabled ? Mastering.Values : null, ContentLight.Enabled ? ContentLight.Values?.MaxCll : null, ContentLight.Enabled ? ContentLight.Values?.MaxFall : null);
        internal MetadataInputState? Input
        {
            get
            {
                if (Mastering.Input is null && ContentLight.Input is null)
                {
                    return null;
                }

                string Text(string key) => (key is "MaxCll" or "MaxFall" ? ContentLight.Input : Mastering.Input)?.GetValueOrDefault(key) ?? "";
                return new(Text("Rx"), Text("Ry"), Text("Gx"), Text("Gy"), Text("Bx"), Text("By"), Text("Wx"), Text("Wy"), Text("MasterMin"), Text("MasterMax"), Text("MaxCll"), Text("MaxFall"));
            }
        }
        internal void Validate()
        {
            if (Mastering is null || ContentLight is null)
            {
                throw new FormatException("Missing HDR metadata settings.");
            }

            foreach (var field in (Mastering.Input ?? []).Concat(ContentLight.Input ?? []))
            {
                if (field.Value is null || field.Value.Length > 128)
                {
                    throw new FormatException("Invalid metadata input text.");
                }
            }

            Values.Validate(true);
            Input?.Validate();
            if (Mastering.Enabled && Mastering.Values is null || ContentLight.Enabled && ContentLight.Values is null)
            {
                throw new FormatException("Missing enabled HDR metadata values.");
            }

            static void CheckInput(Dictionary<string, string>? input, IReadOnlyDictionary<string, double> values)
            {
                foreach (var p in input ?? [])
                {
                    if (!values.TryGetValue(p.Key, out double value) || !double.TryParse(p.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) || !double.IsFinite(parsed) || parsed != value)
                    {
                        throw new FormatException("Confirm the enabled metadata input: " + p.Key);
                    }
                }
            }
            if (Mastering.Enabled)
            {
                var m = Mastering.Values!;
                CheckInput(Mastering.Input, new Dictionary<string, double> { { "Rx", m.Red.X }, { "Ry", m.Red.Y }, { "Gx", m.Green.X }, { "Gy", m.Green.Y }, { "Bx", m.Blue.X }, { "By", m.Blue.Y }, { "Wx", m.White.X }, { "Wy", m.White.Y }, { "MasterMin", m.MinimumNits }, { "MasterMax", m.MaximumNits } });
            }
            if (ContentLight.Enabled)
            {
                CheckInput(ContentLight.Input, new Dictionary<string, double> { { "MaxCll", ContentLight.Values!.MaxCll }, { "MaxFall", ContentLight.Values.MaxFall } });
            }

            foreach (var p in Mastering.Input ?? [])
            {
                if (p.Key is not "Rx" and not "Ry" and not "Gx" and not "Gy" and not "Bx" and not "By" and not "Wx" and not "Wy" and not "MasterMin" and not "MasterMax")
                {
                    throw new FormatException("Invalid mastering input field.");
                }
            }

            foreach (var p in ContentLight.Input ?? [])
            {
                if (p.Key is not "MaxCll" and not "MaxFall")
                {
                    throw new FormatException("Invalid content light input field.");
                }
            }
        }
    }
    internal sealed record FFmpegWriterPreset(FFmpegWriterOptions Options, VideoEncoderSettings VideoEncoder, AudioEncoderSettings AudioEncoder)
    {
        [Newtonsoft.Json.JsonConstructor]
        public FFmpegWriterPreset() : this(new(), new(), new()) { }
    }
    internal sealed record WriterVideoHistory(Dictionary<string, VideoEncoderSettings> Encoders, Dictionary<string, string> LastByBackend)
    {
        internal static WriterVideoHistory Empty => new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        internal WriterVideoHistory Copy() => new(Encoders.ToDictionary(p => p.Key, p => p.Value with { Modes = new(p.Value.Modes, StringComparer.Ordinal) }, StringComparer.Ordinal), new(LastByBackend, StringComparer.Ordinal));
    }
    internal sealed record WriterAudioHistoryValues(Dictionary<string, AudioEncoderSettings> Encoders, Dictionary<string, string> LastByContainer)
    {
        internal static WriterAudioHistoryValues Empty => new(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        internal WriterAudioHistoryValues Copy() => new(Encoders.ToDictionary(p => p.Key, p => p.Value with { Bitrates = new(p.Value.Bitrates, StringComparer.Ordinal) }, StringComparer.Ordinal), new(LastByContainer, StringComparer.Ordinal));
    }
}
