using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Project;
using YukkuriMovieMaker.Resources.Icons;
using YMM4ColorManagementPlugin.FileWriter.FFmpeg.Planning;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    /// <summary>ホストのスタイルで表示する設定画面です。検証済みの変更不可の値をファクトリーに渡します。</summary>
    internal sealed partial class WriterSettingsEditor : ScrollViewer
    {
        private readonly Dictionary<string, object> cells = new();
        private readonly HashSet<CommonComboBox> pendingSelections = new();
        private string selectedPresetKey = "current";
        private readonly Dictionary<string, FrameworkElement> controls = new();
        private readonly Dictionary<string, (double Min, double Max, int Scale, string Label)> numeric = new();
        private readonly Dictionary<FrameworkElement, Grid> rows = new();
        private readonly Dictionary<FrameworkElement, TextBlock> labels = new();
        private readonly FFmpegVideoFileWriterSettings settingsOwner;
        private readonly WriterEncoderEditState encoderEdits;
        private readonly WriterAudioEditState audioEdits;
        private string selectedAudioCodec, selectedAudioMode, selectedAudioChannels, selectedContainer;
        private WriterAudioHistoryValues? proposedAudioHistory;
        internal WriterAudioHistoryValues AudioHistory => proposedAudioHistory ?? audioEdits.History;
        private readonly Expander advancedSettings = new() { Name = "WriterAdvancedSettings" };
        private readonly StackPanel hdrDetails = new() { Name = "WriterHdrMetadata" };
        private bool bitrateInputPending;
        private readonly Button repairFormat = new() { Name = "WriterRepairFormat", HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Button repairDimensions = new() { Name = "WriterRepairDimensions", HorizontalAlignment = HorizontalAlignment.Left };
        private string selectedBackend, selectedCodec, selectedMode;
        private string? selectedAv1Encoder;
        private bool masteringMetadataActive, contentLightMetadataActive;
        private WriterVideoHistory? proposedHistory;
        private string? validationError;
        private bool committing;
        internal WriterVideoHistory History => proposedHistory ?? encoderEdits.History;
        private readonly Action<WriterConfiguration> apply;
        private readonly Action<string?> publishError;
        private readonly Func<WriterConfiguration, WriterEditorOutput> resolve;
        private readonly Func<(string Profile, double White, double? Peak)?>? readProjectColor;
        private readonly Func<WriterPreviewRequest, WriterCommandPreview> buildPreview;
        private readonly Func<WriterConfiguration, string, bool> encoderAvailable;
        private readonly Action<WriterConfiguration, string> validateBinary;
        private readonly Action<long>? generationChanged;
        private readonly Func<long>? currentGeneration;
        private readonly WriterMedia media;
        private readonly int length;
        private readonly TextBlock status = new() { Name = "WriterValidationError", TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 6), Visibility = Visibility.Collapsed };
        private readonly TextBlock command = new() { Name = "WriterVideoPreview", TextWrapping = TextWrapping.Wrap, MinHeight = 26, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock muxCommand = new() { Name = "WriterAudioPreview", TextWrapping = TextWrapping.Wrap, MinHeight = 26, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock gpuEncodingHint = new() { Name = "WriterGpuEncodingHint", TextWrapping = TextWrapping.Wrap, Text = TextResource("GpuEncodingHint") };
        private string previewColorSpace = "sdr-bt709";
        private readonly TextBlock ffmpegFolder = new()
        {
            Name = "WriterEffectiveFfmpegFolder", VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 0, 6, 0)
        };
        private readonly Button selectFfmpegFolder = new() { Name = "WriterSelectFfmpegFolder", Padding = new(2), MinHeight = 26 };
        private string? effectiveFfmpegFolder;
        private string ffmpegPath;
        private readonly CommonComboBox preset = new() { Padding = new(6, 3, 5, 3), MinHeight = 26 };
        private readonly Button presetAction = new() { Name = "WriterPresetAction", Padding = new(2), Margin = new(0) };
        private bool updating = true;
        private bool commandOnlyActive;
        private (FfmpegBinaryProbe.FileRevision File, string Encoder, string Container, string? AudioEncoder)? candidateKey;
        private WriterConfiguration latest;
        private string manualOutputColorSpace;
        private readonly StackPanel panel = new();
        private void ShowStatus(string text)
        {
            status.Text = text;
            status.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }
        internal static string ErrorText(Exception error)
        {
            string message = error.Message;
            // この診断では、どちらの言語でも設定を戻す手順を補う。
            if (message == "HEVC AMF B-frame control has not been verified.")
            {
                return TextResource("ErrorHEVCAMFBFrameControlHasNot");
            }

            // 既存の例外メッセージで診断の種類を判定し、画面に表示する文言を取得する。
            if ((Localization.WriterResources.Culture ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName != "ja")
            {
                return message;
            }

            int separator = message.IndexOf(": ", StringComparison.Ordinal);
            if (separator >= 0)
            {
                string prefix = message[..separator];
                string? key = prefix switch
                {
                    "Missing value" => "MissingValue",
                    "Duplicate option" => "DuplicateOption",
                    "Unsupported video encoder" => "UnsupportedVideoEncoder",
                    "Unsupported pixel format" => "UnsupportedPixelFormat",
                    "Unsupported container" => "UnsupportedContainer",
                    _ when prefix.StartsWith("This option is not allowed in ", StringComparison.Ordinal) => "OptionNotAllowed",
                    _ => null
                };
                if (key is not null)
                {
                    return TextResource(key, message[(separator + 2)..]);
                }
            }

            return message switch
            {
                "Hardware H.264 requires 8-bit YUV 4:2:0; hardware HEVC requires YUV 4:2:0." => TextResource("ErrorHardwareH264Requires8BitYUV"),
                "Unsupported rate control or native speed for this encoder." => TextResource("ErrorUnsupportedRateControlOrNativeSpeedFor"),
                "VBR maximum bitrate must exceed the target and be at most 1000 Mbps." => TextResource("ErrorVBRMaximumBitrateMustExceedTheTarget"),
                "Video bitrate must be 0.001 to 1000 Mbps." => TextResource("ErrorVideoBitrateMustBe0001To"),
                "VBV buffer must be positive and fit a 32-bit integer." => TextResource("ErrorVBVBufferMustBePositiveAndFit"),
                "This settings view is stale. Reopen the output settings." => TextResource("ErrorSettingsViewStale"),
                "Invalid quality value for this rate control." => TextResource("ErrorInvalidQualityValueForThisRateControl"),
                "Project audio frequency is unsupported; select a fixed supported frequency." => TextResource("ErrorProjectAudioFrequencyIsUnsupportedSelectA"),
                "HDR AV1/VP9 requires 10-bit output; change bit depth explicitly." => TextResource("ErrorHDRAV1VP9Requires10BitOutput"),
                "Manual B control is available only for NVENC AV1 (0–7). SVT, VP9 and other AV1 backends use automatic reference structure." => TextResource("ErrorManualBControlIsAvailableOnlyFor"),
                "Invalid AAC rate control or bitrate." => TextResource("ErrorInvalidAACRateControlOrBitrate"),
                "Invalid Opus rate control or bitrate." => TextResource("ErrorInvalidOpusRateControlOrBitrate"),
                "MP4 audio requires AAC-LC; select MKV for this codec." => TextResource("ErrorMP4AudioRequiresAACLCSelectMKV"),
                "Command additions cannot override GUI settings. Select Commands only to specify these options." => TextResource("ErrorCommandAdditionsCannotOverrideGUISettingsSelect"),
                "Video and audio container commands conflict." => TextResource("ErrorVideoAndAudioContainerCommandsConflict"),
                "Specify only one video quality or bitrate option." => TextResource("ErrorSpecifyOnlyOneVideoQualityOrBitrate"),
                "Only AAC audio is supported." => TextResource("ErrorOnlyAACAudioIsSupported"),
                "RGB H.264 requires an explicit -c:v libx264rgb." => TextResource("ErrorRGBH264RequiresAnExplicitC"),
                "Specify container flags in only one command." => TextResource("ErrorSpecifyContainerFlagsInOnlyOneCommand"),
                "Use --cm-speed for hardware speed selection." => TextResource("ErrorUseCmSpeedForHardwareSpeedSelection"),
                "Command text and resolved settings do not match. Reopen the settings and correct the commands." => TextResource("ErrorCommandTextAndResolvedSettingsDoNot"),
                "Enable video or audio output." => TextResource("ErrorEnableVideoOrAudioOutput"),
                "Output dimensions must be between 1 and 16384 pixels per side." => TextResource("ErrorOutputDimensionsOutOfRange"),
                "Invalid audio bitrate." => TextResource("ErrorInvalidAudioBitrate"),
                "Audio options cannot override audio bitrate." => TextResource("ErrorAudioOptionsCannotOverrideAudioBitrate"),
                "Select a hardware encoder." => TextResource("ErrorSelectAHardwareEncoder"),
                "Unsupported AV1 software encoder." => TextResource("ErrorUnsupportedAV1SoftwareEncoder"),
                "libaom is available only in Commands only. Change the video command to libsvtav1 with YUV 4:2:0 before switching to GUI." => TextResource("ErrorLibaomIsAvailableOnlyInCommandsOnly"),
                "AV1 and VP9 output requires YUV." => TextResource("ErrorAV1AndVP9OutputRequiresYUV"),
                "SVT-AV1 requires YUV 4:2:0. For 4:2:2 or 4:4:4, use libaom in Commands only." => TextResource("ErrorSVTAV1RequiresYUV420"),
                "Hardware encoder and codec do not match." => TextResource("ErrorHardwareEncoderAndCodecDoNotMatch"),
                "RGB-coded output is not supported by the hardware backends. Select software encoding for RGB output." => TextResource("ErrorRGBCodedOutputIsNotSupportedBy"),
                "This hardware backend supports 4:2:0 output only. Select software encoding for 4:2:2 or 4:4:4." => TextResource("ErrorThisHardwareBackendSupports420"),
                "Hardware H.264 output supports 8-bit only." => TextResource("ErrorHardwareH264OutputSupports8Bit"),
                "H.264 RGB output supports 8-bit only; choose HEVC for 10-bit RGB." => TextResource("ErrorH264RGBOutputSupports8Bit"),
                "Additional options cannot override the quality, bitrate or speed controls." => TextResource("ErrorAdditionalOptionsCannotOverrideTheQualityBitrate"),
                "Software encoder options cannot be applied to a hardware encoder." => TextResource("ErrorSoftwareEncoderOptionsCannotBeAppliedTo"),
                "Static HDR metadata is supported only by the PQ preset." => TextResource("ErrorStaticHDRMetadataIsSupportedOnlyBy"),
                "Manual HDR metadata requires HEVC output." or "Manual HDR metadata requires HEVC software encoding." => TextResource("ErrorManualHDRMetadataRequiresHEVCOutput"),
                "NVENC CQ must be greater than zero (zero means automatic)." => TextResource("ErrorNVENCCQMustBeGreaterThanZero"),
                "QSV quality must be an integer from 1 to 51." => TextResource("ErrorQSVQualityMustBeAnIntegerFrom"),
                "AMF QP must be an integer from 0 to 51." => TextResource("ErrorAMFQPMustBeAnIntegerFrom"),
                _ => message,
            };
        }

        internal WriterSettingsEditor(WriterConfiguration initial, VideoInfo info, int length, Action<WriterConfiguration> apply, Action<string?> error, Func<WriterConfiguration, WriterEditorOutput> resolve,
            Func<WriterPreviewRequest, WriterCommandPreview> buildPreview, Func<WriterConfiguration, string, bool> encoderAvailable, Action<WriterConfiguration, string> validateBinary,
            Action<long>? generationChanged = null, Func<long>? currentGeneration = null, WriterVideoHistory? initialHistory = null, WriterAudioHistoryValues? initialAudioHistory = null, FFmpegVideoFileWriterSettings? settingsOwner = null,
            Func<(string Profile, double White, double? Peak)?>? readProjectColor = null)
        {
            this.settingsOwner = settingsOwner ?? FFmpegVideoFileWriterSettings.Default;
            this.readProjectColor = readProjectColor;
            initial = WriterCommands.ForEditor(initial);
            this.generationChanged = generationChanged;
            this.currentGeneration = currentGeneration;
            masteringMetadataActive = initial.Metadata.Mastering is not null;
            contentLightMetadataActive = initial.Metadata.MaxCll is not null;
            encoderEdits = new(initialHistory ?? WriterVideoHistory.Empty, initial);
            selectedAv1Encoder = initial.Codec == "av1" && initial.EncodingMode == "software" ? initial.Av1SoftwareEncoder : null;
            selectedBackend = EditorBackend(initial);
            selectedCodec = initial.Codec;
            selectedMode = EditorMode(initial);
            audioEdits = new(initialAudioHistory ?? WriterAudioHistoryValues.Empty, initial);
            selectedAudioCodec = initial.AudioCodec;
            selectedAudioMode = initial.AudioRateControl;
            selectedAudioChannels = initial.AudioChannels.ToString(CultureInfo.InvariantCulture);
            selectedContainer = initial.Container;
            this.apply = apply;
            publishError = error;
            this.resolve = resolve;
            this.buildPreview = buildPreview;
            this.encoderAvailable = encoderAvailable;
            this.validateBinary = validateBinary;
            latest = initial;
            ffmpegPath = initial.FfmpegPath;
            manualOutputColorSpace = initial.OutputColorSpace;
            this.length = length;
            commandOnlyActive = initial.CommandOnly;
            media = new(info.Width, info.Height, info.FPS, 1, info.Hz);
            Margin = new Thickness(8);
            MaxHeight = 580;
            VerticalAlignment = VerticalAlignment.Top;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Content = panel;
            AddFfmpegFolderRow();
            preset.DisplayMemberPath = "Label";
            preset.SelectedValuePath = "Value";
            preset.Name = "WriterPreset";
            var presetRow = new Grid();
            presetRow.ColumnDefinitions.Add(new ColumnDefinition());
            presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            presetRow.Children.Add(preset);
            Grid.SetColumn(presetAction, 1);
            presetRow.Children.Add(presetAction);
            AutomationProperties.SetName(preset, TextResource("Preset"));
            Row(TextResource("Preset"), presetRow);
            RefreshPresets();
            preset.ValueChanged += (_, _) =>
            {
                if (updating)
                {
                    return;
                }

                try
                {
                    LoadPreset();
                }
                catch (Exception ex) { ShowStatus(ErrorText(ex)); publishError(status.Text); }
                finally { UpdatePresetAction(); }
            };
            presetAction.Click += (_, _) =>
            {
                try
                {
                    if (preset.Value is string key && key.StartsWith("user:", StringComparison.Ordinal))
                    {
                        DeletePreset();
                    }
                    else
                    {
                        SavePreset();
                    }
                }
                catch (Exception ex) { ShowStatus(ErrorText(ex)); publishError(status.Text); }
            };
            var root = panel;
            panel = new StackPanel();
            root.Children.Add(new Expander { Name = "WriterVideoSettings", Header = TextResource("VideoSettings"), IsExpanded = true, Content = panel });
            Toggle("Video", TextResource("IncludeVideo"), initial.VideoEnabled);
            panel.Children.Add(status);
            Choice("ResolutionMode", TextResource("Resolution"), initial.UseProjectResolution ? "project" : "custom",
                [new("project", MatchProject(media.Width > 0 && media.Height > 0 ? FormattableString.Invariant($"{media.Width} × {media.Height}") : null)), new("custom", TextResource("Custom"))]);
            Number("OutputWidth", TextResource("WidthPx"), initial.OutputWidth, 1, 16384, 0);
            Number("OutputHeight", TextResource("HeightPx"), initial.OutputHeight, 1, 16384, 0);
            PairNumbers("OutputWidth", "OutputHeight", "WriterResolutionInputs", TextResource("WidthHeightPx"), "×");
            panel.Children.Add(repairDimensions);
            repairDimensions.Click += (_, _) => { if (DimensionRepair() is { } repair) { updating = true; Set("ResolutionMode", "custom"); Set("OutputWidth", repair.Width); Set("OutputHeight", repair.Height); updating = false; Refresh(); } };
            Choice("FrameRateMode", TextResource("FrameRate"), initial.UseProjectFrameRate ? "project" : "custom",
                [new("project", MatchProject(ProjectFrameRate(media))), new("custom", TextResource("Custom"))]);
            Number("FpsNumerator", TextResource("Numerator"), initial.OutputFpsNumerator, 1, int.MaxValue, 0);
            Number("FpsDenominator", TextResource("Denominator"), initial.OutputFpsDenominator, 1, int.MaxValue, 0);
            PairNumbers("FpsNumerator", "FpsDenominator", "WriterFrameRateInputs", TextResource("NumeratorDenominator"), "/");
            Choice("Container", TextResource("Container"), initial.Container, WriterFormatCatalog.Containers.Select(x => new ChoiceValue(x.Token, x.Token.ToUpperInvariant())).ToArray());
            Choice("EncodingMode", TextResource("EncodingMethod"), selectedBackend, BackendChoices());
            panel.Children.Add(gpuEncodingHint);
            Choice("Codec", TextResource("VideoCodec"), initial.Codec, CodecChoices(selectedBackend));
            Choice("QualityMode", TextResource("RateControl"), selectedMode, ModeChoices(selectedBackend));
            Number("Crf", QualityLabel(selectedMode), initial.Crf, 0, 51, 3);
            Number("Bitrate", TextResource("VideoBitrateMbps"), initial.VideoBitrate / 1000000d, .001, 1000, 6);
            Number("MaximumBitrate", TextResource("MaximumBitrateMbps"), initial.MaximumVideoBitrate / 1000000d, .001, 1000, 6);
            Choice("Speed", TextResource("SpeedCompressionPreset"), EncoderControl.Speed(initial), SpeedChoices(selectedBackend));
            Text("Gop", TextResource("GOPInterval"), initial.GopFrames?.ToString(CultureInfo.InvariantCulture) ?? "");
            Text("BFrames", TextResource("BFrames"), initial.BFrames?.ToString(CultureInfo.InvariantCulture) ?? "");
            Number("Vbv", TextResource("VBVSizeMbit"), initial.VbvBufferBits is { } vbv ? vbv / 1000000d : double.NaN, .000001, int.MaxValue / 1000000d, 6);
            Choice("Profile", TextResource("OutputColorSpace"), initial.UseProjectOutput ? "project" : initial.OutputColorSpace, ProfileChoices(MatchProject(null)));
            Number("White", TextResource("SDRReferenceWhiteNit"), initial.ReferenceWhiteNits, 1, 10000);
            Number("Peak", TextResource("HDRTargetPeakNit"), initial.TargetPeakNits, 1, 10000);
            Choice("BitDepth", TextResource("BitDepth"), initial.BitDepth.ToString(CultureInfo.InvariantCulture), WriterFormatCatalog.BitDepths.Order().Select(x => new ChoiceValue(x.ToString(CultureInfo.InvariantCulture), TextResource("BitDepthValue", x))).ToArray());
            Choice("PixelFormat", TextResource("PixelFormat"), initial.PixelFormat, WriterFormatCatalog.PixelFormats.Select(x => new ChoiceValue(x.Token, PixelLabel(x.Token))).ToArray());
            controls["PixelFormat"].ToolTip = TextResource("PixelFormatHelp");
            Choice("Range", TextResource("Range"), initial.Range, [new("limited", TextResource("Limited")), new("full", TextResource("Full"))]);
            CreateMappingControls(initial.OutputMapping);
            repairFormat.Content = TextResource("ChangeTo8BitYUV420");
            repairFormat.Click += (_, _) => { updating = true; if (Get<string>("Codec") == "libx264" && Get<string>("EncodingMode") != "software") { Set("BitDepth", "8"); } Set("PixelFormat", "yuv420"); updating = false; Refresh(); };
            panel.Children.Add(repairFormat);
            var video = panel;
            video.Children.Add(hdrDetails);
            panel = hdrDetails;
            Toggle("Hdr10", TextResource("SetStaticHDRMetadata"), initial.Metadata.IsSet);
            var md = initial.MetadataValues.Mastering ?? initial.Metadata.Mastering ?? new MasteringDisplay(new(double.NaN, double.NaN), new(double.NaN, double.NaN), new(double.NaN, double.NaN), new(double.NaN, double.NaN), double.NaN, double.NaN);
            Number("Wx", TextResource("WhiteX"), md.White.X, 0, 1, 5);
            Number("Wy", TextResource("WhiteY"), md.White.Y, 0, 1, 5);
            PairNumbers("Wx", "Wy", "WriterWhitePointInputs", TextResource("WhiteXY"), ",");
            Number("Rx", TextResource("RedX"), md.Red.X, 0, 1, 5);
            Number("Ry", TextResource("RedY"), md.Red.Y, 0, 1, 5);
            PairNumbers("Rx", "Ry", "WriterRedPointInputs", TextResource("RedXY"), ",");
            Number("Gx", TextResource("GreenX"), md.Green.X, 0, 1, 5);
            Number("Gy", TextResource("GreenY"), md.Green.Y, 0, 1, 5);
            PairNumbers("Gx", "Gy", "WriterGreenPointInputs", TextResource("GreenXY"), ",");
            Number("Bx", TextResource("BlueX"), md.Blue.X, 0, 1, 5);
            Number("By", TextResource("BlueY"), md.Blue.Y, 0, 1, 5);
            PairNumbers("Bx", "By", "WriterBluePointInputs", TextResource("BlueXY"), ",");
            Number("MasterMax", TextResource("MasteringMaximumNit"), md.MaximumNits, .0001, 10000, 4);
            Number("MasterMin", TextResource("MasteringMinimumNit"), md.MinimumNits, 0, 10000, 4);
            Number("MaxCll", TextResource("MaxCllNits"), (double?)(initial.MetadataValues.MaxCll ?? initial.Metadata.MaxCll) ?? double.NaN, 1, 65535, 0);
            Number("MaxFall", TextResource("MaxFallNits"), (double?)(initial.MetadataValues.MaxFall ?? initial.Metadata.MaxFall) ?? double.NaN, 1, 65535, 0);
            panel = new StackPanel();
            root.Children.Add(new Expander { Name = "WriterAudioSettings", Header = TextResource("AudioSettings"), IsExpanded = true, Content = panel });
            Toggle("Audio", TextResource("IncludeAudio"), initial.AudioEnabled);
            Choice("AudioCodec", TextResource("AudioCodec"), initial.AudioCodec, AudioCodecChoices(initial.Container));
            Choice("AudioMode", TextResource("AudioRateControl"), initial.AudioRateControl, AudioModeChoices(initial.AudioCodec));
            Number("AudioBitrate", TextResource("AudioBitrateKbps"), initial.AudioBitrate / 1000d, 6, 512, 3);
            Choice("AudioChannels", TextResource("Channels"), selectedAudioChannels, [new("1", TextResource("Mono")), new("2", TextResource("Stereo"))]);
            Choice("AudioHz", TextResource("SampleRate"), initial.AudioSampleRate.ToString(CultureInfo.InvariantCulture), AudioHzChoices(initial.AudioCodec));
            Choice("AudioFormat", TextResource("AudioSampleFormat"), initial.AudioSampleFormat, AudioFormatChoices(initial.AudioCodec));
            Number("AudioCompression", TextResource("FLACCompressionLevel"), initial.AudioCompressionLevel, 0, 12, 0);
            Choice("AudioDither", TextResource("IntegerDither"), initial.AudioDither, [new("auto", TextResource("Automatic16BitTPDF24BitNone")), new("none", TextResource("None")), new("tpdf", TextResource("TPDFTriangular"))]);
            panel = new StackPanel();
            advancedSettings.Header = TextResource("AdvancedSettings");
            advancedSettings.Content = panel;
            advancedSettings.IsExpanded = initial.CommandOnly;
            root.Children.Add(advancedSettings);
            Choice("CommandMode", TextResource("SettingsMode"), initial.CommandOnly ? "commands" : "gui", [new("gui", TextResource("GUIWithCommandAdditions")), new("commands", TextResource("CommandsOnly"))]);
            var additions = WriterCommands.Additions(initial);
            Text("VideoCommand", TextResource("VideoCommand"), initial.CommandOnly ? initial.VideoCommand : additions.Video);
            Row(TextResource("Preview"), command);
            Text("AudioCommand", TextResource("AudioCommand"), initial.CommandOnly ? initial.AudioCommand : additions.Audio);
            Row(TextResource("Preview"), muxCommand);
            AutomationProperties.SetName(command, TextResource("VideoCommandPreview"));
            AutomationProperties.SetName(muxCommand, TextResource("AudioCommandPreview"));
            AutomationProperties.SetHelpText(command, TextResource("VideoCommandPreviewHelp"));
            AutomationProperties.SetHelpText(muxCommand, TextResource("AudioCommandPreviewHelp"));
            command.ToolTip = AutomationProperties.GetHelpText(command);
            muxCommand.ToolTip = AutomationProperties.GetHelpText(muxCommand);
            string help = TextResource("VideoCommandHelp");
            controls["VideoCommand"].ToolTip = help;
            AutomationProperties.SetHelpText(controls["VideoCommand"], help);
            string audioHelp = TextResource("AudioCommandHelp");
            controls["AudioCommand"].ToolTip = audioHelp;
            AutomationProperties.SetHelpText(controls["AudioCommand"], audioHelp);
            if (initial.MetadataInput is { } input)
            {
                foreach (var pair in input.Fields)
                {
                    Set(pair.Key, pair.Value);
                }
            }

            panel = root;
            PopulateEncoder(selectedMode, EditorDraft(initial));
            PopulateAudio(initial.AudioEnabled ? WriterAudioEditState.From(initial) : audioEdits.Restore(initial, initial.AudioCodec), !commandOnlyActive);
            updating = false;
            Refresh(false);
        }
        private static string EditorBackend(WriterConfiguration c)
        {
            try
            {
                return EncoderControl.Backend(c);
            }
            catch (FormatException) when (!c.VideoEnabled) { return "software"; }
        }
        private static string EditorMode(WriterConfiguration c) => c.RateControl.Length > 0 ? c.RateControl : c.VideoEnabled ? EncoderControl.Mode(c) : EncoderControl.DefaultMode(EditorBackend(c), c.Codec);
        private static EncoderDraft EditorDraft(WriterConfiguration c)
        {
            try
            {
                return WriterEncoderEditState.From(c);
            }
            catch (FormatException) when (!c.VideoEnabled) { return WriterEncoderEditState.From(c with { EncodingMode = "software", HardwareEncoder = "", Speed = EncoderControl.DefaultSpeed("software", c.Codec) }); }
        }
        private T Get<T>(string key)
        {
            if (typeof(T) == typeof(double) && numeric.TryGetValue(key, out var limits))
            {
                string text = ((Cell<string>)cells[key]).Value;
                if (!double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | (MappingNumbers.Contains(key) ? NumberStyles.AllowExponent : 0), CultureInfo.InvariantCulture, out double value)
                    || !double.IsFinite(value) || value < limits.Min || value > limits.Max || (limits.Scale == 0 && value != Math.Truncate(value)))
                {
                    throw new FormatException(TextResource("InvalidNumber", limits.Label, limits.Min, limits.Max));
                }

                return (T)(object)value;
            }
            return ((Cell<T>)cells[key]).Value;
        }
        private void Set<T>(string key, T value)
        {
            if (numeric.ContainsKey(key))
            {
                ((Cell<string>)cells[key]).Value = value is double d && double.IsNaN(d) ? "" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                return;
            }
            ((Cell<T>)cells[key]).Value = value;
            if (controls.TryGetValue(key, out var control) && control is CommonComboBox choice)
            {
                QueueSelection(choice, key);
            }
        }
        private void QueueSelection(CommonComboBox control, string? key = null)
        {
            if (!pendingSelections.Add(control))
            {
                return;
            }

            Dispatcher.InvokeAsync(() =>
            {
                pendingSelections.Remove(control);
                bool previous = updating;
                updating = true;
                try
                {
                    // 選択肢を入れ替える途中で、ホスト側の選択が一時的に解除されることがある。モデルの値を保持し、
                    // 現在の選択変更とバインディングのイベントが終わってから再反映する。
                    string selected = key is null ? selectedPresetKey : Get<string>(key);
                    if (key is null)
                    {
                        control.SetCurrentValue(CommonComboBox.ValueProperty, selected);
                    }
                    else
                    {
                        control.GetBindingExpression(CommonComboBox.ValueProperty)?.UpdateTarget();
                    }

                    if (control.Template?.FindName("PART_ComboBox", control) is ComboBox inner)
                    {
                        inner.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();
                        if (inner.Items.OfType<ChoiceValue>().FirstOrDefault(item => item.Value == selected) is { } item)
                        {
                            inner.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, item);
                        }
                    }
                }
                finally { updating = previous; }
            }, System.Windows.Threading.DispatcherPriority.DataBind);
        }
        private Binding Bind<T>(string key, T initial, bool retainOnNull = false)
        {
            var cell = new Cell<T>(initial, () => Changed(key), retainOnNull);
            cells.Add(key, cell);
            return new Binding(nameof(Cell<T>.Value)) { Source = cell, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged };
        }
        private void Row(string label, FrameworkElement control)
        {
            var grid = new Grid { Margin = new(0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
            grid.Children.Add(text);
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
            AutomationProperties.SetName(control, label);
            panel.Children.Add(grid);
            rows[control] = grid;
            labels[control] = text;
        }
        private void Text(string key, string label, string value)
        {
            var control = new TextBox { Name = "Writer" + key, MinWidth = 100, MinHeight = 26, VerticalContentAlignment = VerticalAlignment.Center };
            if (key is "VideoCommand" or "AudioCommand")
            {
                control.AcceptsReturn = true;
                control.TextWrapping = TextWrapping.Wrap;
                control.MinHeight = 52;
            }
            control.SetBinding(TextBox.TextProperty, Bind(key, value));
            controls.Add(key, control);
            Row(label, control);
            control.LostKeyboardFocus += (_, _) => { if (!updating && !committing) { Refresh(); } };
            control.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && (!control.AcceptsReturn || Keyboard.Modifiers.HasFlag(ModifierKeys.Control))) { e.Handled = true; Refresh(); } };
            if (key is "OutputWidth" or "OutputHeight" or "FpsNumerator" or "FpsDenominator" or "White" or "Peak" or "Vbv" or "Gop" or "BFrames"
                or "Crf" or "Bitrate" or "MaximumBitrate" or "AudioBitrate" or "AudioCompression"
                or "ClipNits" or "OutputPeak" or "ToneKnee" or "Exposure" or "Saturation" or "GamutStart")
            {
                AddNumberPresentation(key, control);
            }
        }
        private void Toggle(string key, string label, bool value)
        {
            var control = new ToggleSlider { Name = "Writer" + key, HorizontalAlignment = HorizontalAlignment.Left };
            control.SetBinding(ToggleSlider.ValueProperty, Bind(key, value));
            controls.Add(key, control);
            Row(label, control);
        }
        private void Number(string key, string label, double? value, double min, double max, int scale = 2)
        {
            numeric.Add(key, (min, max, scale, label));
            Text(key, label, value is double number && !double.IsNaN(number) ? number.ToString("G", CultureInfo.InvariantCulture) : "");
            var input = (TextBox)controls[key];
            input.MinHeight = 26;
            input.VerticalContentAlignment = VerticalAlignment.Center;
            AutomationProperties.SetHelpText(input, TextResource("EnterANumberUsingADotAsThe"));
        }
        private void Choice(string key, string label, string value, ChoiceValue[] values)
        {
            if (!values.Any(v => v.Value == value))
            {
                values = values.Append(new ChoiceValue(value, value + TextResource("CurrentValueCorrectionSuffix"))).ToArray();
            }

            var control = new CommonComboBox { Name = "Writer" + key, ItemsSource = values, DisplayMemberPath = "Label", SelectedValuePath = "Value", Padding = new(6, 3, 5, 3), MinHeight = 26 };
            control.SetBinding(CommonComboBox.ValueProperty, Bind(key, value, true));
            controls.Add(key, control);
            Row(label, control);
        }
        private void PairNumbers(string first, string second, string name, string label, string separator)
        {
            var left = controls[first];
            var right = controls[second];
            var leftVisual = NumberVisual(first);
            var rightVisual = NumberVisual(second);
            var leftRow = rows[left];
            var rightRow = rows[right];
            panel.Children.Remove(leftRow);
            panel.Children.Remove(rightRow);
            leftRow.Children.Remove(leftVisual);
            rightRow.Children.Remove(rightVisual);
            var pair = new Grid { Name = name };
            pair.ColumnDefinitions.Add(new ColumnDefinition());
            pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pair.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(leftVisual, 0);
            Grid.SetColumn(rightVisual, 2);
            var divider = new TextBlock { Text = separator, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 8, 0) };
            Grid.SetColumn(divider, 1);
            pair.Children.Add(leftVisual);
            pair.Children.Add(divider);
            pair.Children.Add(rightVisual);
            Row(label, pair);
            rows[left] = rows[pair];
            rows[right] = rows[pair];
        }
        private HdrMetadata ReadMetadataValues(bool validateActive = true)
        {
            var keys = new[] { "Rx", "Ry", "Gx", "Gy", "Bx", "By", "Wx", "Wy", "MasterMin", "MasterMax" };
            bool blank = keys.All(key => string.IsNullOrWhiteSpace(Get<string>(key)));
            MasteringDisplay? md = null;
            try
            {
                md = blank ? null : new MasteringDisplay(new(Get<double>("Rx"), Get<double>("Ry")), new(Get<double>("Gx"), Get<double>("Gy")), new(Get<double>("Bx"), Get<double>("By")), new(Get<double>("Wx"), Get<double>("Wy")), Get<double>("MasterMin"), Get<double>("MasterMax"));
                _ = md?.Encode();
            }
            catch (FormatException) when (!validateActive || !Get<bool>("Hdr10") || !masteringMetadataActive) { md = null; }
            bool cllBlank = string.IsNullOrWhiteSpace(Get<string>("MaxCll")) && string.IsNullOrWhiteSpace(Get<string>("MaxFall"));
            HdrMetadata light = new();
            try
            {
                light = new(null, cllBlank ? null : checked((int)Get<double>("MaxCll")), cllBlank ? null : checked((int)Get<double>("MaxFall")));
                light.Validate(true);
            }
            catch (FormatException) when (!validateActive || !Get<bool>("Hdr10") || !contentLightMetadataActive) { light = new(); }
            return new(md, light.MaxCll, light.MaxFall);
        }
        private void AddFfmpegFolderRow()
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            row.Children.Add(ffmpegFolder);
            Grid.SetColumn(selectFfmpegFolder, 1);
            row.Children.Add(selectFfmpegFolder);
            selectFfmpegFolder.SetResourceReference(ContentControl.ContentProperty, IconKeys.FolderOpen);
            string action = TextResource("SelectFfmpegFolder");
            AutomationProperties.SetName(selectFfmpegFolder, action);
            selectFfmpegFolder.ToolTip = action;
            selectFfmpegFolder.Command = new SelectDirectoryCommand(() => effectiveFfmpegFolder ?? "", folder =>
            {
                // 同じフォルダを選び直した場合は、既存設定の実行ファイル名を維持する。
                string selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                string? current = Path.GetDirectoryName(ffmpegPath);
                if (!string.Equals(current, selected, StringComparison.OrdinalIgnoreCase))
                {
                    ffmpegPath = Path.Combine(selected, "ffmpeg.exe");
                    Refresh();
                }
            });
            Row(TextResource("FFmpegFolder"), row);
        }
        private void UpdateFfmpegFolder()
        {
            effectiveFfmpegFolder = null;
            ffmpegFolder.Text = "";
            ffmpegFolder.ToolTip = null;

            string executable = WriterFfmpegRuntime.ResolveExecutable(ffmpegPath);
            string folder = Path.GetDirectoryName(Path.GetFullPath(executable)) ?? throw new FormatException(TextResource("SelectTheFolderContainingFfmpegExe"));
            string relative = Path.GetRelativePath(AppDirectories.AppDirectory, folder);
            bool insideYmm4 = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
            ffmpegFolder.Text = insideYmm4
                ? relative == "." ? @".\" : @".\" + relative + @"\"
                : folder;
            ffmpegFolder.ToolTip = folder;
            effectiveFfmpegFolder = folder;
        }
        private MetadataInputState ReadMetadataInput() => new(Get<string>("Rx"), Get<string>("Ry"), Get<string>("Gx"), Get<string>("Gy"), Get<string>("Bx"), Get<string>("By"), Get<string>("Wx"), Get<string>("Wy"), Get<string>("MasterMin"), Get<string>("MasterMax"), Get<string>("MaxCll"), Get<string>("MaxFall"));
        private WriterConfiguration Read()
        {
            if (commandOnlyActive)
            {
                return WriterCommands.ResolveEditor(latest with
                {
                    FfmpegPath = ffmpegPath,
                    VideoCommand = Get<string>("VideoCommand"),
                    AudioCommand = Get<string>("AudioCommand"),
                    MetadataValues = ReadMetadataValues(false),
                    MetadataInput = ReadMetadataInput()
                });
            }
            var gui = ReadGui();
            if (!gui.VideoEnabled)
            {
                var audio = WriterCommands.Additional(gui, "", Get<string>("AudioCommand"));
                return audio with
                {
                    VideoOptions = gui.VideoOptions,
                    ContainerOptions = audio.ContainerOptions.Length == 0 ? gui.ContainerOptions : audio.ContainerOptions
                };
            }
            var result = WriterCommands.Additional(gui, Get<string>("VideoCommand"), gui.AudioEnabled ? Get<string>("AudioCommand") : "");
            return result with
            {
                AudioOptions = gui.AudioEnabled ? result.AudioOptions : gui.AudioOptions
            };
        }
        private int? OptionalInteger(string value, int min, int max)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < min || n > max)
            {
                throw new FormatException(TextResource("OptionalIntegerRange", min, max));
            }

            return n;
        }
        private long Bits(string key)
        {
            _ = Get<double>(key);
            if (!decimal.TryParse(Get<string>(key), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal mbit)
                || mbit * 1000000 != decimal.Truncate(mbit * 1000000))
            {
                throw new FormatException(TextResource("SpecifyWholeBits"));
            }

            return checked((long)(mbit * 1000000));
        }
        private WriterConfiguration ReadGui()
        {
            if (!Get<bool>("Video"))
            {
                return ReadAudioGui(latest with
                {
                    VideoEnabled = false,
                    FfmpegPath = ffmpegPath,
                    Container = Get<string>("Container"),
                    CommandOnly = false,
                    VideoCommand = "",
                    AudioCommand = ""
                });
            }

            var metadata = ReadMetadataValues();
            var activeMetadata = new HdrMetadata(masteringMetadataActive ? metadata.Mastering : null, contentLightMetadataActive ? metadata.MaxCll : null, contentLightMetadataActive ? metadata.MaxFall : null);
            if (Get<bool>("Hdr10") && !activeMetadata.IsSet)
            {
                throw new FormatException(TextResource("EnterValuesForTheEnabledMetadataFields"));
            }

            string mode = Get<string>("QualityMode"), codec = Get<string>("Codec"), backend = Get<string>("EncodingMode"), profile = Get<string>("Profile");
            var stored = WriterEncoderHistory.Restore(encoderEdits.History, latest, backend, codec, mode, selectedAv1Encoder);
            bool bitrate = mode is "abr" or "vbr" or "cbr", project = profile == "project", hdr = profile.StartsWith("hdr-", StringComparison.Ordinal);
            bool projectSize = Get<string>("ResolutionMode") == "project", projectFps = Get<string>("FrameRateMode") == "project";
            long videoBitrate = bitrate ? ReadVideoBitrate() : stored.VideoBitrate;
            return ReadAudioGui(WriterEncoderHistory.Select(new WriterConfiguration
            {
                FfmpegPath = ffmpegPath,
                Container = Get<string>("Container"),
                VideoEnabled = true,
                RateControl = mode,
                Crf = bitrate ? stored.Crf : ReadOptionalNumber("Crf") ?? EncoderControl.DefaultQuality(backend, codec),
                VideoBitrate = videoBitrate,
                MaximumVideoBitrate = mode != "vbr" ? stored.MaximumVideoBitrate
                    : NumberIsBlank("MaximumBitrate") && videoBitrate < WriterConfiguration.DefaultMaximumVideoBitrate ? WriterConfiguration.DefaultMaximumVideoBitrate
                    : Bits("MaximumBitrate"),
                VbvBufferBits = mode is "vbr" or "cbr" && !string.IsNullOrWhiteSpace(Get<string>("Vbv")) ? Bits("Vbv") : null,
                GopFrames = OptionalInteger(Get<string>("Gop"), 1, 1000000),
                BFrames = OptionalInteger(Get<string>("BFrames"), 0, 16),
                Speed = Get<string>("Speed"),
                UseProjectResolution = projectSize,
                OutputWidth = projectSize ? latest.OutputWidth : checked((int?)ReadOptionalNumber("OutputWidth")),
                OutputHeight = projectSize ? latest.OutputHeight : checked((int?)ReadOptionalNumber("OutputHeight")),
                UseProjectFrameRate = projectFps,
                OutputFpsNumerator = projectFps ? latest.OutputFpsNumerator : checked((int?)ReadOptionalNumber("FpsNumerator")),
                OutputFpsDenominator = projectFps ? latest.OutputFpsDenominator : checked((int?)ReadOptionalNumber("FpsDenominator")),
                BitDepth = int.Parse(Get<string>("BitDepth"), CultureInfo.InvariantCulture),
                PixelFormat = Get<string>("PixelFormat"),
                Range = Get<string>("Range"),
                UseProjectOutput = project,
                OutputColorSpace = project ? manualOutputColorSpace : profile,
                ReferenceWhiteNits = project ? latest.ReferenceWhiteNits : ReadOptionalNumber("White"),
                TargetPeakNits = !project && hdr ? ReadOptionalNumber("Peak") : latest.TargetPeakNits,
                OutputMapping = ReadMapping(),
                Metadata = Get<bool>("Hdr10") ? activeMetadata : new(),
                MetadataValues = metadata,
                MetadataInput = ReadMetadataInput(),
            }, backend, codec, selectedAv1Encoder));
        }
        private WriterConfiguration ReadAudioGui(WriterConfiguration c)
        {
            if (!Get<bool>("Audio"))
            {
                return c with
                {
                    AudioEnabled = false,
                    AudioCodec = latest.AudioCodec,
                    AudioRateControl = latest.AudioRateControl,
                    AudioChannels = latest.AudioChannels,
                    AudioSampleRate = latest.AudioSampleRate,
                    AudioSampleFormat = latest.AudioSampleFormat,
                    AudioCompressionLevel = latest.AudioCompressionLevel,
                    AudioDither = latest.AudioDither,
                    AudioBitrate = latest.AudioBitrate,
                    AudioOptions = latest.AudioOptions
                };
            }

            string codec = Get<string>("AudioCodec");
            bool lossy = codec is "aac" or "opus";
            int channels = int.Parse(Get<string>("AudioChannels"), CultureInfo.InvariantCulture);
            double bits = lossy ? ReadOptionalNumber("AudioBitrate") * 1000 ?? WriterAudioHistory.DefaultBitrate(codec, channels) : latest.AudioBitrate;
            if (Math.Abs(bits - Math.Round(bits)) > .0000001)
            {
                throw new FormatException(TextResource("SpecifyBitrateInWholeBitsPerSecond"));
            }

            return c with
            {
                AudioEnabled = true,
                AudioCodec = codec,
                AudioRateControl = lossy ? Get<string>("AudioMode") : "lossless",
                AudioChannels = channels,
                AudioSampleRate = codec == "opus" ? 48000 : int.Parse(Get<string>("AudioHz"), CultureInfo.InvariantCulture),
                AudioSampleFormat = lossy ? "f32" : Get<string>("AudioFormat"),
                AudioCompressionLevel = codec == "flac" ? (int?)ReadOptionalNumber("AudioCompression") ?? WriterConfiguration.DefaultAudioCompressionLevel
                    : WriterConfiguration.DefaultAudioCompressionLevel,
                AudioDither = Get<string>("AudioDither"),
                AudioBitrate = checked((int)Math.Round(bits))
            };
        }
        private static string PixelLabel(string value) => TextResource(value switch
        {
            "rgb" => "PixelLabelRGB",
            "yuv420" => "PixelLabelYUV420",
            "yuv422" => "PixelLabelYUV422",
            _ => "PixelLabelYUV444"
        });
        private static string ProfileLabel(string value) => TextResource(value switch
        {
            "sdr-bt709" => "ProfileLabelSDRBT709",
            "sdr-bt2020" => "ProfileLabelSDRBT2020",
            "srgb" => "ProfileLabelSDRsRGB",
            "hdr-bt2100-pq" => "ProfileLabelHDRBT2100PQ",
            _ => "ProfileLabelHDRBT2100HLG"
        });
        private string QualityLabel(string mode) => mode == "cqp" ? TextResource("QPFixedQuantizationStrength") : TextResource("QualityValue", mode.ToUpperInvariant());
        private ChoiceValue[] ModeChoices(string backend) => EncoderControl.Modes(backend, selectedCodec).Select(mode => new ChoiceValue(mode, mode switch { "abr" => TextResource("AverageBitrate"), "vbr" => TextResource("VariableBitrateVBR"), "cbr" => TextResource("ConstantBitrateCBR"), "cqp" => TextResource("FixedQuantizationCQP"), _ => TextResource("QualityMode", mode.ToUpperInvariant()) })).ToArray();
        private ChoiceValue[] SpeedChoices(string backend) => EncoderControl.Speeds(backend, selectedCodec, selectedAv1Encoder).Select(speed => new ChoiceValue(speed, speed switch { "p1" => TextResource("SpeedP1"), "p7" => TextResource("SpeedP7"), "speed" => TextResource("Speed"), "balanced" => TextResource("Balanced"), "quality" => TextResource("Quality"), _ => speed.StartsWith('p') ? speed.ToUpperInvariant() : speed })).ToArray();
        private static bool SupportsCodec(string backend, string codec) => backend == "software" || BackendCatalog.Items.Single(b => b.Token == "hardware").Encoders.ContainsKey(codec + ":" + backend);
        private ChoiceValue[] CodecChoices(string backend) => WriterFormatCatalog.Codecs.Where(c => SupportsCodec(backend, c.Token)).Select(c => new ChoiceValue(c.Token, TextResource(c.Token switch
            {
                "libx264" => "CodecH264",
                "libx265" => "CodecHevc",
                "av1" => "CodecAv1",
                _ => "CodecVp9"
            }))).ToArray();
        private ChoiceValue[] AudioCodecChoices(string container) => (container == "mp4" ? new[] { "aac" } : new[] { "aac", "opus", "flac", "pcm" }).Select(c => new ChoiceValue(c, TextResource(c switch
            {
                "aac" => "CodecAac",
                "opus" => "CodecOpus",
                "flac" => "CodecFlac",
                _ => "CodecPcm"
            }))).ToArray();
        private ChoiceValue[] AudioModeChoices(string codec) => (codec == "opus" ? new[] { "vbr", "cvbr", "cbr" } : codec == "aac" ? new[] { "abr" } : new[] { "lossless" }).Select(m => new ChoiceValue(m, m switch { "vbr" => TextResource("VariableBitrateVBR"), "cvbr" => TextResource("ConstrainedVBRCVBR"), "cbr" => TextResource("ConstantBitrateCBR"), "abr" => TextResource("AverageBitrateABR"), _ => TextResource("Lossless") })).ToArray();
        private ChoiceValue[] AudioHzChoices(string codec) => (codec == "opus" ? new[] { 48000 } : codec == "aac" ? new[] { 0, 44100, 48000 } : new[] { 0, 44100, 48000, 88200, 96000 })
            .Select(h => new ChoiceValue(h.ToString(CultureInfo.InvariantCulture), h == 0 ? MatchProject(media.SampleRate > 0 ? TextResource("SampleRateHz", media.SampleRate) : null) : TextResource("SampleRateHz", h))).ToArray();
        private ChoiceValue[] AudioFormatChoices(string codec) => (codec == "flac" ? new[] { "s16", "s24" } : codec == "pcm" ? new[] { "s16", "s24", "f32" } : new[] { "f32" }).Select(f => new ChoiceValue(f, f switch { "s16" => TextResource("Value16BitInteger"), "s24" => TextResource("Value24BitInteger"), _ => TextResource("Value32BitFloat") })).ToArray();
        private AudioDraft ReadAudioDraft() => new(selectedAudioMode, selectedAudioChannels, Get<string>("AudioBitrate"), Get<string>("AudioHz"), Get<string>("AudioFormat"), Get<string>("AudioCompression"), Get<string>("AudioDither"), Get<string>("AudioCommand"));
        private void PopulateAudio(AudioDraft draft, bool additions = true)
        {
            bool previous = updating;
            updating = true;
            try
            {
                if (selectedAudioCodec is "flac" or "pcm")
                {
                    draft = draft with
                    {
                        Mode = "lossless"
                    };
                }

                selectedAudioMode = draft.Mode;
                selectedAudioChannels = draft.Channels;
                numeric["AudioBitrate"] = (selectedAudioCodec == "opus" ? draft.Channels == "1" ? 6 : 12 : 8, selectedAudioCodec == "opus" ? draft.Channels == "1" ? 256 : 510 : 512, 3, TextResource("AudioBitrateKbps"));
                SetChoices("AudioCodec", AudioCodecChoices(Get<string>("Container")), selectedAudioCodec);
                SetChoices("AudioMode", AudioModeChoices(selectedAudioCodec), draft.Mode);
                Set("AudioChannels", draft.Channels);
                Set("AudioBitrate", draft.Bitrate);
                SetChoices("AudioHz", AudioHzChoices(selectedAudioCodec), selectedAudioCodec == "opus" ? "48000" : draft.Hz);
                SetChoices("AudioFormat", AudioFormatChoices(selectedAudioCodec), draft.Format);
                Set("AudioCompression", draft.Compression);
                Set("AudioDither", draft.Dither);
                if (additions)
                {
                    Set("AudioCommand", draft.Additions);
                }
            }
            finally { updating = previous; }
        }
        private ChoiceValue[] BackendChoices() => new[] { new ChoiceValue("software", TextResource("Software")), new("qsv", TextResource("BackendQSV")), new("nvenc", TextResource("BackendNVENC")), new("amf", TextResource("BackendAMF")) };
        private void SetChoices(string key, ChoiceValue[] values, string selected)
        {
            if (!values.Any(v => v.Value == selected))
            {
                values = values.Append(new ChoiceValue(selected, selected + TextResource("CurrentValueCorrectionSuffix"))).ToArray();
            }

            bool previous = updating;
            updating = true;
            try
            {
                ((CommonComboBox)controls[key]).ItemsSource = values;
                Set(key, selected);
            }
            finally { updating = previous; }
        }

        private EncoderDraft Draft() => new(Get<string>("Crf"), Get<string>("Bitrate"), Get<string>("MaximumBitrate"), Get<string>("Vbv"), Get<string>("Speed"), Get<string>("Gop"), Get<string>("BFrames"), Get<string>("BitDepth"), Get<string>("PixelFormat"));
        private void PopulateEncoder(string mode, EncoderDraft draft)
        {
            bool previous = updating;
            updating = true;
            try
            {
                SetChoices("QualityMode", ModeChoices(selectedBackend), mode);
                SetChoices("Speed", SpeedChoices(selectedBackend), draft.Speed);
                if (draft.BitDepth.Length > 0)
                {
                    Set("BitDepth", draft.BitDepth);
                }

                if (draft.PixelFormat.Length > 0)
                {
                    Set("PixelFormat", draft.PixelFormat);
                }

                Set("Crf", draft.Quality);
                Set("Bitrate", draft.Bitrate);
                bitrateInputPending = false;
                Set("MaximumBitrate", draft.Maximum);
                Set("Vbv", draft.Buffer);
                Set("Gop", draft.Gop);
                Set("BFrames", draft.BFrames);
                bool modern = EncoderControl.Modern(selectedCodec);
                double min = mode == "icq" || modern && (mode == "cq" || selectedBackend == "amf") ? 1 : 0, max = modern ? selectedBackend == "amf" ? 255 : 63 : 51;
                labels[controls["Crf"]].Text = QualityLabel(mode);
                AutomationProperties.SetName(controls["Crf"], QualityLabel(mode));
                numeric["Crf"] = (min, max, modern || mode is "icq" or "cqp" ? 0 : 3, QualityLabel(mode));
            }
            finally { updating = previous; }
        }
        private void Changed(string key)
        {
            if (updating)
            {
                return;
            }

            // 部分プリセットの読み込みだけでは、保持していた無効な設定グループを有効にしない。
            // 利用者が有効化または編集した時点で、そのグループを新しい要求に含める。
            if (Get<bool>("Hdr10"))
            {
                if (key == "Hdr10")
                {
                    masteringMetadataActive = contentLightMetadataActive = true;
                }
                else if (key is "Wx" or "Wy" or "Rx" or "Ry" or "Gx" or "Gy" or "Bx" or "By" or "MasterMax" or "MasterMin")
                {
                    masteringMetadataActive = true;
                }
                else if (key is "MaxCll" or "MaxFall")
                {
                    contentLightMetadataActive = true;
                }
            }
            if (controls.TryGetValue(key, out var control) && control is TextBox)
            {
                if (key == "Bitrate")
                {
                    bitrateInputPending = true;
                }

                if (key is "Bitrate" or "Vbv" or "Gop" or "BFrames")
                {
                    UpdateEncoderNumberHints();
                }
                else if (key == "OutputPeak")
                {
                    UpdateMappingEnabled(!commandOnlyActive, Get<bool>("Video"));
                }

                return;
            }
            if (!commandOnlyActive && key is "EncodingMode" or "Codec" or "QualityMode")
            {
                encoderEdits.Capture(selectedBackend, selectedCodec, selectedMode, Draft(), selectedAv1Encoder);
                string backend = Get<string>("EncodingMode"), codec = Get<string>("Codec");
                string? av1Encoder = null;
                bool effectiveHdr = (Get<string>("Profile") == "project" ? previewColorSpace : Get<string>("Profile")).StartsWith("hdr-", StringComparison.Ordinal);
                if (key == "EncodingMode" && !SupportsCodec(backend, codec))
                {
                    codec = encoderEdits.LastCodec(backend, effectiveHdr ? "libx265" : "libx264");
                }

                bool first = !encoderEdits.HasTarget(backend, codec, av1Encoder);
                string format = Get<string>("PixelFormat"), depth = Get<string>("BitDepth");
                var restored = encoderEdits.Restore(latest, backend, codec, key == "QualityMode" ? Get<string>("QualityMode") : null, av1Encoder);
                selectedBackend = backend;
                selectedCodec = codec;
                selectedMode = restored.Mode;
                selectedAv1Encoder = av1Encoder;
                bool previous = updating;
                updating = true;
                try
                {
                    SetChoices("Codec", CodecChoices(backend), codec);
                }
                finally { updating = previous; }
                var draft = restored.Draft;
                if (first)
                {
                    bool modern = EncoderControl.Modern(codec), hdr = (Get<string>("Profile") == "project" ? previewColorSpace : Get<string>("Profile")).StartsWith("hdr-", StringComparison.Ordinal);
                    if ((backend != "software" || codec == "av1" && av1Encoder is null) && format != "yuv420" || codec == "libx264" && format == "rgb" && depth == "10")
                    {
                        format = "yuv420";
                    }

                    if (modern && hdr && depth != "10" || backend != "software" && codec == "libx264" && depth != "8")
                    {
                        depth = hdr ? "10" : "8";
                    }

                    draft = draft with
                    {
                        PixelFormat = format,
                        BitDepth = depth
                    };
                }
                PopulateEncoder(restored.Mode, draft);
            }
            if (!commandOnlyActive && key is "AudioCodec" or "AudioMode" or "AudioChannels" or "Container")
            {
                audioEdits.Capture(selectedAudioCodec, ReadAudioDraft(), selectedContainer);
                string codec = Get<string>("AudioCodec");
                if (key == "Container" && !AudioCodecChoices(Get<string>("Container")).Any(c => c.Value == codec))
                {
                    codec = audioEdits.LastCodec(Get<string>("Container"));
                }

                var draft = audioEdits.Restore(latest with
                {
                    Container = Get<string>("Container")
                }, codec, key == "AudioMode" ? Get<string>("AudioMode") : null, key == "AudioChannels" ? int.Parse(Get<string>("AudioChannels"), CultureInfo.InvariantCulture) : null);
                selectedAudioCodec = codec;
                selectedContainer = Get<string>("Container");
                PopulateAudio(draft);
            }
            if (!commandOnlyActive && key is "Codec" or "EncodingMode" or "Container" or "Profile")
            {
                try
                {
                    DisableIneligibleHdrMetadata();
                }
                catch (Exception error) { UpdateOutputPresentation(); UpdateEnabled(); validationError = ErrorText(error); ShowStatus(validationError); publishError(validationError); return; }
            }
            Refresh();
        }
        private void RefreshEncoderCandidates()
        {
            var draft = WriterFfmpegRuntime.Resolve(latest with
            {
                FfmpegPath = ffmpegPath,
                Container = Get<string>("Container"),
                AudioEnabled = Get<bool>("Audio"),
                AudioCodec = Get<string>("AudioCodec"),
                AudioSampleFormat = Get<string>("AudioFormat")
            });
            string codec = Get<string>("Codec");
            string encoder = codec == "av1" && selectedAv1Encoder == "libaom-av1" ? "libaom-av1" : WriterFormatCatalog.Codec(codec).SoftwareEncoder;
            var file = FfmpegBinaryProbe.FileRevision.Read(draft.FfmpegPath);
            string? audioEncoder = draft.AudioEnabled ? AudioControl.Encoder(draft) : null;
            var key = (file, encoder, draft.Container, audioEncoder);
            if (candidateKey == key)
            {
                return;
            }

            var choices = BackendChoices().Select(choice =>
            {
                if (choice.Value != "software")
                {
                    return choice;
                }

                string reason = file.Length is null ? TextResource("FfmpegUnselectedSuffix")
                    : encoder.Length > 0 && encoderAvailable(draft, encoder) ? "" : TextResource("EncoderUnavailableSuffix");
                return choice with
                {
                    Label = choice.Label + reason
                };
            }).ToArray();
            bool previous = updating;
            updating = true;
            try
            {
                SetChoices("EncodingMode", choices, selectedBackend);
            }
            finally { updating = previous; }
            candidateKey = key;
        }
        internal void CommitForOutput()
        {
            // 標準の出力ダイアログは Writer ファクトリーより先に閉じる。ここで通常の設定を読み直して検証し、
            // 閉じた画面が保持していたプロジェクトと色確認用のコンテキストを再利用しない。
            try
            {
                var config = Read();
                media.Validate();
                config.Validate();
                WriterConfigurationValidator.ValidateCombination(config);
                if (config.AudioEnabled)
                {
                    _ = AudioEncodingPlanResolver.Resolve(config, media);
                }

                proposedHistory = WriterEncoderHistory.Remember(encoderEdits.History, config);
                proposedAudioHistory = WriterAudioHistory.Remember(audioEdits.History, config);
                apply(config);
                encoderEdits.Accept(proposedHistory);
                audioEdits.Accept(proposedAudioHistory);
                latest = config;
                validationError = null;
                publishError(null);
            }
            catch (Exception error)
            {
                validationError = ErrorText(error);
                publishError(validationError);
                throw new InvalidOperationException(validationError, error);
            }
            finally { proposedHistory = null; proposedAudioHistory = null; }
        }
        private void DisableIneligibleHdrMetadata()
        {
            if (commandOnlyActive || !Get<bool>("Hdr10"))
            {
                return;
            }

            string codec = Get<string>("Codec"), profile = Get<string>("Profile");
            if (profile == "project")
            {
                // 再評価中のメタデータをいったん外して、現在のプロジェクトの出力指定を解決する。
                // 直前のプレビューは以前の手動プロファイルに基づく場合がある。
                var query = WriterCommands.WithoutMetadata(latest with
                {
                    UseProjectOutput = true,
                    CommandOnly = false
                });
                var resolved = resolve(query);
                if (!resolved.ProjectAvailable)
                {
                    return;
                }

                profile = resolved.EffectiveOutputColorSpaceId;
                if (!WriterFormatCatalog.DeliveryProfiles.Any(item => item.Token == profile))
                {
                    return;
                }
            }
            if (profile == "hdr-bt2100-pq" && (codec is "libx265" or "av1" || codec == "vp9" && Get<string>("Container") == "mkv"))
            {
                return;
            }

            bool previous = updating;
            updating = true;
            try
            {
                Set("Hdr10", false);
            }
            finally { updating = previous; }
        }
        private void Refresh(bool save = true)
        {
            if (updating || committing)
            {
                return;
            }

            bitrateInputPending = false;
            committing = true;
            SetPresetSelection("current");
            try
            {
                UpdateFfmpegFolder();
                UpdateOutputPresentation();
                bool requested = Get<string>("CommandMode") == "commands";
                if (requested != commandOnlyActive)
                {
                    try
                    {
                        var current = Read();
                        current.Validate();
                        WriterConfigurationValidator.ValidateCombination(current);
                        var currentOutput = resolve(current);
                        if (current.VideoEnabled && (!current.UseProjectOutput || currentOutput.ProjectAvailable))
                        {
                            _ = EncodingPlanResolver.Resolve(current, media, currentOutput.EffectiveOutputColorSpaceId);
                        }

                        if (requested)
                        {
                            latest = current;
                            var text = WriterCommands.FromSettings(current);
                            updating = true;
                            Set("VideoCommand", text.Video);
                            Set("AudioCommand", text.Audio);
                            commandOnlyActive = true;
                            updating = false;
                        }
                        else
                        {
                            if (EncoderControl.IsAom(current))
                            {
                                throw new FormatException(TextResource("ErrorLibaomIsAvailableOnlyInCommandsOnly"));
                            }

                            encoderEdits.ClearSelectedDraft(current);
                            audioEdits.ClearSelected(current);
                            Populate(current with
                            {
                                CommandOnly = false,
                                VideoCommand = "",
                                AudioCommand = ""
                            });
                        }
                    }
                    catch { updating = true; Set("CommandMode", commandOnlyActive ? "commands" : "gui"); updating = false; throw; }
                }
                if (!commandOnlyActive && Get<string>("Profile") != "project")
                {
                    manualOutputColorSpace = Get<string>("Profile");
                }

                if (!commandOnlyActive && Get<bool>("Video"))
                {
                    RefreshEncoderCandidates();
                }

                var config = Read();
                media.Validate();
                config.Validate();
                WriterConfigurationValidator.ValidateCombination(config);
                if (config.AudioEnabled)
                {
                    _ = AudioEncodingPlanResolver.Resolve(config, media);
                }

                if (config.VideoEnabled)
                {
                    var plan = resolve(config);
                    if (!plan.IsAccepted)
                    {
                        throw new InvalidOperationException(plan.ReasonCode);
                    }

                    previewColorSpace = plan.EffectiveOutputColorSpaceId;
                    bool projectUnavailable = config.UseProjectOutput && !plan.ProjectAvailable;
                    mappingDisplayPeak = projectUnavailable ? null : previewColorSpace.StartsWith("hdr-", StringComparison.Ordinal) ? plan.TargetPeakNits : plan.ReferenceWhiteNits;
                    if (!projectUnavailable)
                    {
                        _ = EncodingPlanResolver.Resolve(config, media, previewColorSpace);
                    }

                    ShowPreviews(config, previewColorSpace, projectUnavailable);
                    ShowStatus("");
                }
                else
                {
                    _ = resolve(config);
                    ShowPreviews(config, previewColorSpace);
                    ShowStatus("");
                }
                proposedHistory = WriterEncoderHistory.Remember(encoderEdits.History, config);
                proposedAudioHistory = WriterAudioHistory.Remember(audioEdits.History, config);
                if (save)
                {
                    apply(config);
                    encoderEdits.Accept(proposedHistory);
                    audioEdits.Accept(proposedAudioHistory);
                    if (commandOnlyActive)
                    {
                        encoderEdits.ClearSelectedDraft(config);
                        audioEdits.ClearSelected(config);
                    }
                }
                latest = config;
                if (commandOnlyActive)
                {
                    Populate(config, false);
                }

                var execution = WriterFfmpegRuntime.Resolve(config);
                if (!System.IO.File.Exists(execution.FfmpegPath))
                {
                    throw new InvalidOperationException(TextResource("SelectTheFolderContainingFfmpegExe"));
                }

                validateBinary(execution, previewColorSpace);
                validationError = null;
                publishError(null);
            }
            catch (Exception error)
            {
                validationError = ErrorText(error);
                ShowStatus(validationError + TextResource("PreviousValidPreviewNotice"));
                publishError(validationError);
            }
            finally { proposedHistory = null; proposedAudioHistory = null; updating = false; committing = false; UpdateEnabled(); }
        }
        private void ShowRow(string key, bool show)
        {
            rows[controls[key]].Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        private (int BeforeWidth, int BeforeHeight, int Width, int Height)? DimensionRepair()
        {
            int width = media.Width, height = media.Height;
            if (Get<string>("ResolutionMode") == "custom")
            {
                try
                {
                    width = checked((int?)ReadOptionalNumber("OutputWidth")) ?? width;
                    height = checked((int?)ReadOptionalNumber("OutputHeight")) ?? height;
                }
                catch (FormatException)
                {
                    return null;
                }
            }

            if (width < 1 || height < 1 || width > 16384 || height > 16384)
            {
                return null;
            }

            string format = Get<string>("PixelFormat");
            int sx = format is "yuv420" or "yuv422" ? 2 : 1, sy = format == "yuv420" ? 2 : 1;
            int nextWidth = (width + sx - 1) / sx * sx, nextHeight = (height + sy - 1) / sy * sy;
            return (nextWidth != width || nextHeight != height) && nextWidth <= 16384 && nextHeight <= 16384 ? (width, height, nextWidth, nextHeight) : null;
        }
        private void UpdateEnabled()
        {
            bool video = Get<bool>("Video"), audio = Get<bool>("Audio"), gui = !commandOnlyActive;
            foreach (var pair in controls)
            {
                pair.Value.IsEnabled = gui || pair.Key is "CommandMode" or "VideoCommand" or "AudioCommand";
            }

            foreach (var key in new[] { "QualityMode", "Crf", "Bitrate", "MaximumBitrate", "Speed", "ResolutionMode", "OutputWidth", "OutputHeight", "FrameRateMode", "FpsNumerator", "FpsDenominator", "Codec", "EncodingMode", "Profile", "BitDepth", "PixelFormat", "Range", "White", "Peak", "Tone", "Gamut" })
            {
                ShowRow(key, video);
            }

            UpdateMappingEnabled(gui, video);
            string mode = Get<string>("QualityMode"), backend = Get<string>("EncodingMode"), codec = Get<string>("Codec"), profile = Get<string>("Profile");
            bool rate = mode is "abr" or "vbr" or "cbr", vbv = mode is "vbr" or "cbr", customSize = Get<string>("ResolutionMode") == "custom", customFps = Get<string>("FrameRateMode") == "custom";
            gpuEncodingHint.Visibility = video && gui && readProjectColor is not null && backend == "nvenc" && codec is "libx265" or "av1"
                && string.IsNullOrWhiteSpace(ffmpegPath) && string.IsNullOrWhiteSpace(Get<string>("VideoCommand")) && string.IsNullOrWhiteSpace(Get<string>("AudioCommand"))
                ? Visibility.Visible : Visibility.Collapsed;
            ShowRow("Crf", video && !rate);
            ShowRow("Bitrate", video && rate);
            ShowRow("MaximumBitrate", video && mode == "vbr");
            labels[controls["Bitrate"]].Text = mode == "cbr" ? TextResource("TargetBitrateMbps") : TextResource("AverageBitrateMbps");
            AutomationProperties.SetName(controls["Bitrate"], labels[controls["Bitrate"]].Text);
            UpdateProjectNumber("OutputWidth", media.Width > 0 ? media.Width : null, !customSize, gui && video);
            UpdateProjectNumber("OutputHeight", media.Height > 0 ? media.Height : null, !customSize, gui && video);
            bool hasProjectFps = HasProjectFrameRate(media);
            UpdateProjectNumber("FpsNumerator", hasProjectFps ? media.FpsNumerator : null, !customFps, gui && video);
            UpdateProjectNumber("FpsDenominator", hasProjectFps ? media.FpsDenominator : null, !customFps, gui && video);
            UpdateProjectNumber("White", displayedProject?.White, profile == "project", gui && video);
            bool hdr = profile.StartsWith("hdr-", StringComparison.Ordinal);
            UpdateProjectNumber("Peak", profile == "project" || hdr ? displayedProject?.Peak : null, !hdr, gui && video);
            UpdateProjectChoice(profile);
            var dimensions = DimensionRepair();
            repairDimensions.Visibility = video && dimensions is not null ? Visibility.Visible : Visibility.Collapsed;
            repairDimensions.IsEnabled = gui;
            if (dimensions is { } change)
            {
                repairDimensions.Content = TextResource("ApplyDimensions", change.BeforeWidth, change.BeforeHeight, change.Width, change.Height);
            }

            ShowRow("Gop", video);
            ShowRow("Vbv", video && vbv);
            UpdateEncoderNumberHints();
            bool manualB = EncoderControl.Modern(codec) ? codec == "av1" && backend == "nvenc" : !(backend == "amf" && codec == "libx265");
            ShowRow("BFrames", video && (manualB || !string.IsNullOrEmpty(Get<string>("BFrames"))));
            bool metadata = Get<bool>("Hdr10"), eligible = (profile == "project" ? previewColorSpace : profile) == "hdr-bt2100-pq" && (codec is "libx265" or "av1" || codec == "vp9" && Get<string>("Container") == "mkv");
            hdrDetails.Visibility = video && eligible ? Visibility.Visible : Visibility.Collapsed;
            controls["Hdr10"].IsEnabled = gui && video && eligible;
            foreach (var key in new[] { "Wx", "Wy", "Rx", "Ry", "Gx", "Gy", "Bx", "By", "MasterMax", "MasterMin", "MaxCll", "MaxFall" })
            {
                ShowRow(key, video && metadata);
            }

            string audioCodec = Get<string>("AudioCodec");
            bool lossy = audioCodec is "aac" or "opus", integer = !lossy && Get<string>("AudioFormat") != "f32";
            ShowRow("AudioCodec", audio);
            ShowRow("AudioMode", audio && audioCodec == "opus");
            ShowRow("AudioBitrate", audio && lossy);
            ShowRow("AudioChannels", audio);
            ShowRow("AudioHz", audio);
            ShowRow("AudioFormat", audio && !lossy);
            ShowRow("AudioCompression", audio && audioCodec == "flac");
            ShowRow("AudioDither", audio && integer);
            controls["AudioHz"].IsEnabled = gui && audio && audioCodec != "opus";
            numeric["AudioBitrate"] = (audioCodec == "opus" ? Get<string>("AudioChannels") == "1" ? 6 : 12 : 8, audioCodec == "opus" ? Get<string>("AudioChannels") == "1" ? 256 : 510 : 512, 3, TextResource("AudioBitrateKbps"));
            bool previous = updating;
            updating = true;
            try
            {
                SetChoices("Codec", CodecChoices(backend), codec);
                SetChoices("AudioCodec", AudioCodecChoices(Get<string>("Container")), audioCodec);
                var depths = backend != "software" && codec == "libx264" || codec == "libx264" && Get<string>("PixelFormat") == "rgb" ? new[] { 8 } : new[] { 8, 10 };
                SetChoices("BitDepth", depths.Select(d => new ChoiceValue(d.ToString(CultureInfo.InvariantCulture), TextResource("BitDepthValue", d))).ToArray(), Get<string>("BitDepth"));
                var formats = backend != "software" || codec == "av1" && selectedAv1Encoder is null ? new[] { "yuv420" } : EncoderControl.Modern(codec) ? new[] { "yuv420", "yuv422", "yuv444" } : codec == "libx264" && Get<string>("BitDepth") == "10" ? new[] { "yuv420", "yuv422", "yuv444" } : new[] { "rgb", "yuv420", "yuv422", "yuv444" };
                SetChoices("PixelFormat", formats.Select(p => new ChoiceValue(p, PixelLabel(p))).ToArray(), Get<string>("PixelFormat"));
            }
            finally { updating = previous; }
            bool invalidHardware = (backend != "software" || codec == "av1" && selectedAv1Encoder is null) && (Get<string>("PixelFormat") != "yuv420" || codec == "libx264" && Get<string>("BitDepth") != "8"), invalidRgb = codec == "libx264" && Get<string>("PixelFormat") == "rgb" && Get<string>("BitDepth") == "10";
            repairFormat.Visibility = video && (invalidHardware || invalidRgb) ? Visibility.Visible : Visibility.Collapsed;
            repairFormat.IsEnabled = gui;
            repairFormat.Content = codec == "libx264" && backend != "software" ? TextResource("ChangeTo8BitYUV420") : TextResource("ChangeToYUV420KeepBit");
        }
        private void ShowPreviews(WriterConfiguration c, string colorSpace, bool projectUnavailable = false)
        {
            if (projectUnavailable)
            {
                command.Text = TextResource("ProjectColorPreviewUnavailable");
                var audioOnly = c with
                {
                    VideoEnabled = false
                };
                var target = EncodingPlanResolver.ResolveOutputTarget(audioOnly);
                muxCommand.Text = c.AudioEnabled ? buildPreview(new(audioOnly, media, null, target, length)).Audio : TextResource("NoAudio");
                return;
            }
            var videoPlan = c.VideoEnabled ? EncodingPlanResolver.Resolve(c, media, colorSpace) : null;
            var outputTarget = videoPlan?.OutputTarget ?? EncodingPlanResolver.ResolveOutputTarget(c);
            var preview = buildPreview(new(c, media, videoPlan, outputTarget, length));
            if (!c.VideoEnabled)
            {
                command.Text = TextResource("NoVideo");
            }
            else
            {
                command.Text = preview.Video;
            }

            if (!c.AudioEnabled)
            {
                muxCommand.Text = TextResource("NoAudio");
                return;
            }
            muxCommand.Text = preview.Audio;
        }
        private void RefreshPresets()
        {
            bool previous = updating;
            updating = true;
            try
            {
                preset.ItemsSource = new[] { new ChoiceValue("current", TextResource("CurrentSettingsCustom")) }.Concat(WriterFormatCatalog.DeliveryProfiles.Select(x => new ChoiceValue(x.Token, TextResource("DeliveryPreset", ProfileLabel(x.Token), TextResource(x.DefaultCodec == "libx264" ? "PresetH264" : "PresetHevc")))))
                    .Concat(settingsOwner.PresetNames.Select(name => new ChoiceValue("user:" + name, name))).ToArray();
                selectedPresetKey = "current";
                preset.Value = selectedPresetKey;
                QueueSelection(preset);
            }
            finally { updating = previous; UpdatePresetAction(); }
        }
        private static string EncoderLabel(string name) => name.Split('_').Last().ToUpperInvariant();
        private void UpdatePresetAction()
        {
            bool saved = preset.Value is string key && key.StartsWith("user:", StringComparison.Ordinal);
            string label = saved ? TextResource("DeletePreset") : TextResource("SavePreset");
            presetAction.SetResourceReference(ContentControl.ContentProperty, saved ? IconKeys.Delete : IconKeys.ContentSave);
            presetAction.ToolTip = label;
            AutomationProperties.SetName(presetAction, label);
        }
        private void SetPresetSelection(string key)
        {
            bool previous = updating;
            updating = true;
            try
            {
                selectedPresetKey = key;
                preset.Value = key;
                QueueSelection(preset);
            }
            finally { updating = previous; UpdatePresetAction(); }
        }
        private void LoadPreset()
        {
            var key = preset.Value as string ?? throw new FormatException(TextResource("SelectAPreset"));
            if (key == "current")
            {
                return;
            }

            if (!commandOnlyActive)
            {
                encoderEdits.Capture(selectedBackend, selectedCodec, selectedMode, Draft(), selectedAv1Encoder);
                audioEdits.Capture(selectedAudioCodec, ReadAudioDraft(), selectedContainer);
            }
            var value = key.StartsWith("user:", StringComparison.Ordinal) ? settingsOwner.ReadPreset(key[5..]) : (new WriterConfiguration { FfmpegPath = ffmpegPath }.SelectPreset(key), WriterVideoHistory.Empty);
            var config = value.Item1;
            config.Validate();
            encoderEdits.ReplaceTarget(config, value.Item2);
            audioEdits.ReplaceTarget(config, key.StartsWith("user:", StringComparison.Ordinal) ? settingsOwner.ReadPresetAudioHistory(key[5..]) : WriterAudioHistoryValues.Empty);
            Populate(config);
            Refresh();
            SetPresetSelection(key);
        }
        private void Populate(WriterConfiguration config, bool commands = true)
        {
            config = WriterCommands.ForEditor(config);
            bool previous = updating;
            updating = true;
            try
            {
                selectedAv1Encoder = config.Codec == "av1" && config.EncodingMode == "software" ? config.Av1SoftwareEncoder : null;
                selectedBackend = EditorBackend(config);
                selectedCodec = config.Codec;
                selectedMode = EditorMode(config);
                selectedAudioCodec = config.AudioCodec;
                selectedAudioMode = config.AudioRateControl;
                selectedAudioChannels = config.AudioChannels.ToString(CultureInfo.InvariantCulture);
                selectedContainer = config.Container;
                ffmpegPath = config.FfmpegPath;
                Set("Container", config.Container);
                Set("Codec", config.Codec);
                manualOutputColorSpace = config.OutputColorSpace;
                Set("Profile", config.UseProjectOutput ? "project" : config.OutputColorSpace);
                Set("ResolutionMode", config.UseProjectResolution ? "project" : "custom");
                Set("OutputWidth", config.OutputWidth);
                Set("OutputHeight", config.OutputHeight);
                Set("Video", config.VideoEnabled);
                latest = config;
                Set("BitDepth", config.BitDepth.ToString(CultureInfo.InvariantCulture));
                Set("PixelFormat", config.PixelFormat);
                Set("Range", config.Range);
                Set("EncodingMode", selectedBackend);
                Set("FrameRateMode", config.UseProjectFrameRate ? "project" : "custom");
                Set("FpsNumerator", config.OutputFpsNumerator);
                Set("FpsDenominator", config.OutputFpsDenominator);
                Set("White", config.ReferenceWhiteNits);
                Set("Peak", config.TargetPeakNits);
                PopulateMapping(config.OutputMapping);
                PopulateEncoder(selectedMode, EditorDraft(config));
                Set("Audio", config.AudioEnabled);
                PopulateAudio(WriterAudioEditState.From(config), commands);
                commandOnlyActive = config.CommandOnly;
                Set("CommandMode", config.CommandOnly ? "commands" : "gui");
                if (commandOnlyActive && commands)
                {
                    advancedSettings.IsExpanded = true;
                }

                if (commands)
                {
                    var additions = WriterCommands.Additions(config);
                    Set("VideoCommand", config.CommandOnly ? config.VideoCommand : additions.Video);
                    Set("AudioCommand", config.CommandOnly ? config.AudioCommand : additions.Audio);
                }
                masteringMetadataActive = config.Metadata.Mastering is not null;
                contentLightMetadataActive = config.Metadata.MaxCll is not null;
                Set("Hdr10", config.Metadata.IsSet);
                foreach (string field in new[] { "Rx", "Ry", "Gx", "Gy", "Bx", "By", "Wx", "Wy", "MasterMin", "MasterMax", "MaxCll", "MaxFall" })
                {
                    Set(field, double.NaN);
                }

                if ((config.MetadataValues.Mastering ?? config.Metadata.Mastering) is { } md)
                {
                    Set("Rx", md.Red.X);
                    Set("Ry", md.Red.Y);
                    Set("Gx", md.Green.X);
                    Set("Gy", md.Green.Y);
                    Set("Bx", md.Blue.X);
                    Set("By", md.Blue.Y);
                    Set("Wx", md.White.X);
                    Set("Wy", md.White.Y);
                    Set("MasterMin", md.MinimumNits);
                    Set("MasterMax", md.MaximumNits);
                }
                if ((config.MetadataValues.MaxCll ?? config.Metadata.MaxCll) is { } cll)
                {
                    Set("MaxCll", (double)cll);
                    Set("MaxFall", (double)(config.MetadataValues.MaxFall ?? config.Metadata.MaxFall)!.Value);
                }
                if (config.MetadataInput is { } input)
                {
                    foreach (var pair in input.Fields)
                    {
                        Set(pair.Key, pair.Value);
                    }
                }
            }
            finally { updating = previous; }
        }
        private void SavePreset()
        {
            var config = Read();
            config.Validate();
            WriterConfigurationValidator.ValidateCombination(config);
            var settings = settingsOwner;
            string nameHint = TextResource("EnterAPresetNameOf180Characters");
            string name = "", message = nameHint;
            while (true)
            {
                var dialog = new InputDialog(TextResource("EnterPresetName"), message, name)
                {
                    Owner = Window.GetWindow(this),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                name = dialog.Value?.Trim() ?? "";
                string? error = name.Length is < 1 or > 80 ? nameHint : settings.PresetNames.Contains(name)
                    ? TextResource("ThatPresetAlreadyExistsChooseAnotherName") : null;
                if (error is null)
                {
                    break;
                }

                message = error;
            }
            var savedGeneration = settings.AddPreset(name, config, currentGeneration?.Invoke(), History, AudioHistory);
            generationChanged?.Invoke(savedGeneration);
            RefreshPresets();
            SetPresetSelection("user:" + name);
        }
        private void DeletePreset()
        {
            if (preset.Value is not string key || !key.StartsWith("user:", StringComparison.Ordinal))
            {
                throw new FormatException(TextResource("SelectASavedPreset"));
            }

            if (MessageBox.Show(Window.GetWindow(this), TextResource("DeletePresetConfirmation", key[5..]),
                TextResource("DeletePreset"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                return;
            }

            var savedGeneration = settingsOwner.DeletePreset(key[5..], currentGeneration?.Invoke());
            generationChanged?.Invoke(savedGeneration);
            RefreshPresets();
        }
        private sealed class Cell<T>(T initial, Action changed, bool retainOnNull = false) : INotifyPropertyChanged
        {
            private T value = initial;
            public T Value
            {
                get => value; set
                {
                    if (retainOnNull && value is null || EqualityComparer<T>.Default.Equals(this.value, value))
                    {
                        return;
                    }

                    this.value = value;
                    PropertyChanged?.Invoke(this, new(nameof(Value)));
                    changed();
                }
            }
            public event PropertyChangedEventHandler? PropertyChanged;
        }
        private sealed record ChoiceValue(string Value, string Label);
    }
}
