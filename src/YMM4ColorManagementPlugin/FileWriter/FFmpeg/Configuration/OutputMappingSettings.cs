using System.Text.Json.Serialization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Configuration
{
    // 手動入力の保存値と編集途中の文字列は設定側に残す。ジョブとキャッシュには Effective だけを渡す。
    internal sealed record OutputMappingSettings
    {
        public ToneMappingSettings Tone { get; init; } = new();
        public GamutMappingSettings Gamut { get; init; } = new();
        public Dictionary<string, string> Input { get; init; } = new(StringComparer.Ordinal);

        internal OutputMappingSettings Effective()
        {
            Validate();
            return new()
            {
                Tone = Tone.Method == "clip"
                ? new()
                {
                    Method = "clip",
                    Clip = Tone.Clip.Automatic ? new() : Tone.Clip
                }
                : new()
                {
                    Method = "mobius",
                    Mobius = Tone.Mobius.Automatic
                    ? new()
                    {
                        InputPeakNits = Tone.Mobius.InputPeakNits
                    }
                    : Tone.Mobius
                },
                Gamut = Gamut.Method == "clip" ? new() : Gamut,
            };
        }

        internal OutputMappingSettings WithSelected(OutputMappingSettings selected)
        {
            var input = new Dictionary<string, string>(Input, StringComparer.Ordinal);
            void Applied(string key, double? value)
            {
                if (value is not double number)
                {
                    input[key] = "";
                    return;
                }

                if (input.TryGetValue(key, out var text) && double.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture, out var previous) && previous == value)
                {
                    return;
                }

                input[key] = number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            }
            var tone = Tone with
            {
                Method = selected.Tone.Method
            };
            if (tone.Method == "clip")
            {
                tone = tone with
                {
                    Clip = selected.Tone.Clip.Automatic ? Tone.Clip with
                    {
                        Automatic = true
                    } : selected.Tone.Clip
                };
                if (!tone.Clip.Automatic)
                {
                    Applied("ClipNits", tone.Clip.ClippingLuminanceNits);
                }
            }
            else
            {
                tone = tone with
                {
                    Mobius = selected.Tone.Mobius.Automatic ? Tone.Mobius with
                    {
                        Automatic = true,
                        InputPeakNits = selected.Tone.Mobius.InputPeakNits
                    } : selected.Tone.Mobius
                };
                Applied("InputPeak", tone.Mobius.InputPeakNits);
                if (!tone.Mobius.Automatic)
                {
                    Applied("OutputPeak", tone.Mobius.TargetPeakNits);
                    Applied("ToneKnee", tone.Mobius.Knee);
                    Applied("Exposure", tone.Mobius.ExposureEv);
                    Applied("Saturation", tone.Mobius.HighlightSaturation);
                }
            }
            var gamut = Gamut with
            {
                Method = selected.Gamut.Method
            };
            if (gamut.Method == "luminance-soft")
            {
                gamut = selected.Gamut;
                Applied("GamutStart", gamut.SoftCompression.StartPercent);
            }
            return new()
            {
                Tone = tone,
                Gamut = gamut,
                Input = input
            };
        }

        internal void Validate()
        {
            if (Tone is null || Gamut is null || Tone.Clip is null || Tone.Mobius is null || Gamut.SoftCompression is null || Input is null)
            {
                throw new FormatException("Missing output mapping settings.");
            }

            if (Input.Any(p => p.Value is null || p.Value.Length > 128 || p.Key is not "ClipNits" and not "InputPeak" and not "OutputPeak" and not "ToneKnee" and not "Exposure" and not "Saturation" and not "GamutStart"))
            {
                throw new FormatException("Invalid output mapping input draft.");
            }

            void Check(string key, double? value, bool allowsDefault = false)
            {
                if (!Input.TryGetValue(key, out var text) || (value is null || allowsDefault) && string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                if (!double.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign | System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowExponent, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed) || parsed != value)
                {
                    throw new FormatException("Confirm the output mapping input: " + key);
                }
            }
            if (Tone.Method == "clip")
            {
                if (!Tone.Clip.Automatic)
                {
                    Check("ClipNits", Tone.Clip.ClippingLuminanceNits);
                }
            }
            else
            {
                Check("InputPeak", Tone.Mobius.InputPeakNits);
                if (!Tone.Mobius.Automatic)
                {
                    Check("OutputPeak", Tone.Mobius.TargetPeakNits);
                    Check("ToneKnee", Tone.Mobius.Knee);
                    Check("Exposure", Tone.Mobius.ExposureEv);
                    Check("Saturation", Tone.Mobius.HighlightSaturation);
                }
            }
            if (Gamut.Method == "luminance-soft")
            {
                Check("GamutStart", Gamut.SoftCompression.StartPercent, allowsDefault: Gamut.SoftCompression.StartPercent == SoftCompressionSettings.DefaultStartPercent);
            }

            static bool In(double x, double min, double max) => double.IsFinite(x) && x >= min && x <= max;
            static bool InOrAutomatic(double? x, double min, double max) => x is null || In(x.Value, min, max);
            var tone = Tone;
            bool automatic = tone.Method == "clip" ? tone.Clip.Automatic : tone.Mobius.Automatic;
            if (tone.Method is not "clip" and not "mobius" || Gamut.Method is not "clip" and not "luminance-soft"
                || tone.Method == "mobius" && !In(tone.Mobius.InputPeakNits, .001, 10000)
                || !automatic && (tone.Method == "clip" ? !In(tone.Clip.ClippingLuminanceNits, 0, 10000)
                    : !InOrAutomatic(tone.Mobius.TargetPeakNits, 0, 10000) || !InOrAutomatic(tone.Mobius.Knee, 0, 10000)
                      || !InOrAutomatic(tone.Mobius.ExposureEv, -16, 16) || !InOrAutomatic(tone.Mobius.HighlightSaturation, 0, 100))
                || Gamut.Method == "luminance-soft" && !In(Gamut.SoftCompression.StartPercent, 0, 99))
            {
                throw new FormatException("Invalid output mapping method or parameter.");
            }
        }
    }
    internal sealed record ToneMappingSettings
    {
        public string Method { get; init; } = "clip";
        public ClipMappingSettings Clip { get; init; } = new();
        public MobiusMappingSettings Mobius { get; init; } = new();
    }
    internal sealed record ClipMappingSettings
    {
        public bool Automatic { get; init; } = true;
        [JsonPropertyName("ClippingNits"), Newtonsoft.Json.JsonProperty("ClippingNits")]
        public double ClippingLuminanceNits { get; init; } = 100;
    }
    internal sealed record MobiusMappingSettings
    {
        internal const double AutomaticExposureEv = 0;
        internal const double AutomaticHighlightSaturation = 100;
        internal static double AutomaticKnee(double targetPeak) => targetPeak * .5;

        public bool Automatic { get; init; } = true;
        [JsonPropertyName("InputPeak"), Newtonsoft.Json.JsonProperty("InputPeak")]
        public double InputPeakNits { get; init; } = 1000;
        // Automatic は旧設定の一括指定も読み込み、手動設定の null は欄ごとの自動を表す。
        [JsonPropertyName("OutputPeak"), Newtonsoft.Json.JsonProperty("OutputPeak", NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
        public double? TargetPeakNits { get; init; } = 100;
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
        public double? Knee { get; init; } = 50;
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
        public double? ExposureEv { get; init; } = AutomaticExposureEv;
        [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Include)]
        public double? HighlightSaturation { get; init; } = AutomaticHighlightSaturation;
    }
    internal sealed record GamutMappingSettings
    {
        public string Method { get; init; } = "clip";
        public SoftCompressionSettings SoftCompression { get; init; } = new();
    }
    internal sealed record SoftCompressionSettings
    {
        internal const double DefaultStartPercent = 80;
        public double StartPercent { get; init; } = DefaultStartPercent;
    }
}
