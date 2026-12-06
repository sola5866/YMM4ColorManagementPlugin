using System.Globalization;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    internal sealed partial class WriterSettingsEditor
    {
        private static string TextResource(string key, params object[] arguments) => Localization.WriterResources.Get(key, arguments: arguments);
        private double? mappingDisplayPeak;
        private static readonly string[] MappingNumbers = ["ClipNits", "InputPeak", "OutputPeak", "ToneKnee", "Exposure", "Saturation", "GamutStart"];
        private static readonly string[] AutomaticMobiusNumbers = ["OutputPeak", "ToneKnee", "Exposure", "Saturation"];

        private void CreateMappingControls(OutputMappingSettings m)
        {
            Choice("Tone", TextResource("ToneMapping"), m.Tone.Method, [new("clip", TextResource("Clip")), new("mobius", TextResource("Mobius"))]);
            Number("ClipNits", TextResource("ClippingLuminanceNit"), m.Tone.Clip.ClippingLuminanceNits, 0, 10000, 3);
            Number("InputPeak", TextResource("InputPeakNit"), m.Tone.Mobius.InputPeakNits, .001, 10000, 3);
            Number("OutputPeak", TextResource("OutputPeakNit"), m.Tone.Mobius.TargetPeakNits, 0, 10000, 3);
            Number("ToneKnee", TextResource("KneeNit"), m.Tone.Mobius.Knee, 0, 10000, 3);
            Number("Exposure", TextResource("ExposureEV"), m.Tone.Mobius.ExposureEv, -16, 16, 3);
            Number("Saturation", TextResource("HighlightSaturation"), m.Tone.Mobius.HighlightSaturation, 0, 100, 3);
            Choice("Gamut", TextResource("GamutMapping"), m.Gamut.Method, [new("clip", TextResource("Clip")), new("luminance-soft", TextResource("LuminancePreservingSoftCompression"))]);
            Number("GamutStart", TextResource("CompressionStart"), m.Gamut.SoftCompression.StartPercent, 0, 99, 3);
            PopulateMappingNumbers(m);

            // 入力ピークには利用者が指定した条件を使う。検出値やプロジェクトのピークからは補わない。
            controls["InputPeak"].ToolTip = TextResource("InputPeakHelp");
        }

        private OutputMappingSettings ReadMapping()
        {
            var before = latest.OutputMapping;
            bool clip = Get<string>("Tone") == "clip", soft = Get<string>("Gamut") == "luminance-soft";
            var clipping = clip ? ReadOptionalNumber("ClipNits") : null;
            var mobius = before.Tone.Mobius;
            if (!clip)
            {
                double? target = ReadOptionalNumber("OutputPeak"), knee = ReadOptionalNumber("ToneKnee");
                double? exposure = ReadOptionalNumber("Exposure"), saturation = ReadOptionalNumber("Saturation");
                mobius = mobius with
                {
                    Automatic = target is null && knee is null && exposure is null && saturation is null,
                    InputPeakNits = Get<double>("InputPeak"),
                    TargetPeakNits = target,
                    Knee = knee,
                    ExposureEv = exposure,
                    HighlightSaturation = saturation
                };
            }

            return new()
            {
                Tone = new()
                {
                    Method = Get<string>("Tone"),
                    Clip = clip ? new()
                    {
                        Automatic = clipping is null,
                        ClippingLuminanceNits = clipping ?? before.Tone.Clip.ClippingLuminanceNits
                    } : before.Tone.Clip,
                    Mobius = mobius
                },
                Gamut = new()
                {
                    Method = Get<string>("Gamut"),
                    SoftCompression = soft ? new()
                    {
                        StartPercent = ReadOptionalNumber("GamutStart") ?? SoftCompressionSettings.DefaultStartPercent
                    } : before.Gamut.SoftCompression
                },
                Input = MappingNumbers.ToDictionary(k => k, Get<string>, StringComparer.Ordinal)
            };
        }

        private void PopulateMapping(OutputMappingSettings m)
        {
            Set("Tone", m.Tone.Method);
            Set("Gamut", m.Gamut.Method);
            PopulateMappingNumbers(m);
        }

        private void PopulateMappingNumbers(OutputMappingSettings m)
        {
            var clip = m.Tone.Clip;
            var mobius = m.Tone.Mobius;
            double?[] values =
            [
                clip.Automatic ? null : clip.ClippingLuminanceNits, mobius.InputPeakNits,
                mobius.Automatic ? null : mobius.TargetPeakNits, mobius.Automatic ? null : mobius.Knee,
                mobius.Automatic ? null : mobius.ExposureEv, mobius.Automatic ? null : mobius.HighlightSaturation,
                m.Gamut.SoftCompression.StartPercent
            ];
            for (int i = 0; i < MappingNumbers.Length; i++)
            {
                string key = MappingNumbers[i];
                Set(key, values[i] is double value
                    ? m.Input.GetValueOrDefault(key) ?? value.ToString("R", CultureInfo.InvariantCulture)
                    : "");
            }
        }

        private double? MappingKneeCandidate()
        {
            try
            {
                var target = ReadOptionalNumber("OutputPeak") ?? mappingDisplayPeak;
                return target is double peak ? MobiusMappingSettings.AutomaticKnee(peak) : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private void UpdateMappingEnabled(bool gui, bool video)
        {
            bool clip = Get<string>("Tone") == "clip", soft = Get<string>("Gamut") == "luminance-soft";
            ShowRow("ClipNits", video && clip);
            ShowRow("InputPeak", video && !clip);
            foreach (string key in AutomaticMobiusNumbers)
            {
                ShowRow(key, video && !clip);
            }

            ShowRow("GamutStart", video && soft);
            bool enabled = gui && video;
            ShowNumber("ClipNits", FiniteNumber(mappingDisplayPeak), false, false, enabled && clip);
            ShowNumber("OutputPeak", FiniteNumber(mappingDisplayPeak), false, false, enabled && !clip);
            ShowNumber("ToneKnee", FiniteNumber(!clip ? MappingKneeCandidate() : null), false, false, enabled && !clip);
            ShowNumber("Exposure", FiniteNumber(MobiusMappingSettings.AutomaticExposureEv), false, false, enabled && !clip);
            ShowNumber("Saturation", FiniteNumber(MobiusMappingSettings.AutomaticHighlightSaturation), false, false, enabled && !clip);
            ShowNumber("GamutStart", FiniteNumber(SoftCompressionSettings.DefaultStartPercent), false, false, enabled && soft);
        }
    }
}
