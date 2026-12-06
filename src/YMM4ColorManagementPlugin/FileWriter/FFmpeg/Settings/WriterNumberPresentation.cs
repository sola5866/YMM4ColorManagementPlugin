using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Settings
{
    internal sealed partial class WriterSettingsEditor
    {
        private sealed class NumberPresentation(TextBox input, Grid container, TextBlock hint, Binding draftBinding)
        {
            internal TextBox Input { get; } = input;
            internal Grid Container { get; } = container;
            internal TextBlock Hint { get; } = hint;
            internal Binding DraftBinding { get; } = draftBinding;
            internal bool SeparateFromDraft
            {
                get; set;
            }
            internal bool CanAdopt
            {
                get; set;
            }
            internal bool Dismissed
            {
                get; set;
            }
            internal string Candidate { get; set; } = "";
            internal bool ShowsCandidate => !Dismissed && Candidate.Length > 0 && string.IsNullOrWhiteSpace(Input.Text);

            internal void UpdateHint()
            {
                bool visible = ShowsCandidate;
                Hint.Text = visible ? Candidate : "";
                Hint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private readonly Dictionary<string, NumberPresentation> numberPresentations = new();
        private (string Profile, double White, double? Peak)? displayedProject;
        private string? displayedProjectChoice;

        private void UpdateOutputPresentation()
        {
            displayedProject = null;
            mappingDisplayPeak = null;
            if (!Get<bool>("Video"))
            {
                return;
            }

            if (readProjectColor is not null)
            {
                try
                {
                    displayedProject = readProjectColor();
                }
                catch (InvalidOperationException) { /* プロジェクトが閉じている場合は、出力の解決処理が使用時にその状態を報告する。 */ }
            }
            var profile = Get<string>("Profile");
            if (profile == "project")
            {
                if (displayedProject is { } project)
                {
                    mappingDisplayPeak = project.Profile.StartsWith("hdr-", StringComparison.Ordinal) ? project.Peak : project.White;
                }

                return;
            }
            try
            {
                mappingDisplayPeak = profile.StartsWith("hdr-", StringComparison.Ordinal)
                    ? ReadOptionalNumber("Peak") ?? displayedProject?.Peak
                    : ReadOptionalNumber("White") ?? displayedProject?.White;
            }
            catch (FormatException) { /* 編集中の値が無効なら、自動マッピングの参考値は出さない。 */ }
        }

        private static string MatchProject(string? value) => value is null ? TextResource("MatchProject")
            : TextResource("MatchProjectValue", value);

        private static bool HasProjectFrameRate(WriterMedia value) => value.FpsNumerator > 0 && value.FpsDenominator > 0;

        internal static string? ProjectFrameRate(WriterMedia value) => !HasProjectFrameRate(value) ? null
            : TextResource("FrameRateValue", value.FpsDenominator == 1
                ? value.FpsNumerator.ToString(CultureInfo.InvariantCulture)
                : FormattableString.Invariant($"{value.FpsNumerator}/{value.FpsDenominator}"));

        private static ChoiceValue[] ProfileChoices(string projectLabel) =>
            [new("project", projectLabel), .. WriterFormatCatalog.DeliveryProfiles.Select(x => new ChoiceValue(x.Token, ProfileLabel(x.Token)))];

        private void UpdateProjectChoice(string selected)
        {
            var profile = displayedProject?.Profile;
            var label = MatchProject(WriterFormatCatalog.DeliveryProfiles.Any(x => x.Token == profile) ? ProfileLabel(profile!) : null);
            if (displayedProjectChoice == label)
            {
                return;
            }

            displayedProjectChoice = label;
            SetChoices("Profile", ProfileChoices(label), selected);
        }

        private FrameworkElement NumberVisual(string key) => numberPresentations.TryGetValue(key, out var value)
            ? value.Container : controls[key];

        private void AddNumberPresentation(string key, TextBox input)
        {
            var hint = new TextBlock
            {
                Name = input.Name + "Hint",
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 3, 0),
                Visibility = Visibility.Collapsed
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, SystemColors.GrayTextBrushKey);
            var container = new Grid();
            var row = rows[input];
            row.Children.Remove(input);
            Grid.SetColumn(input, 0);
            container.Children.Add(input);
            container.Children.Add(hint);
            Grid.SetColumn(container, 1);
            row.Children.Add(container);
            var presentation = new NumberPresentation(input, container, hint, BindingOperations.GetBinding(input, TextBox.TextProperty)!);
            numberPresentations.Add(key, presentation);
            input.PreviewKeyDown += (_, e) => HandleNumberKey(key, presentation, e);
            input.LostKeyboardFocus += (_, _) => { presentation.Dismissed = false; presentation.UpdateHint(); };
            input.TextChanged += (_, _) => presentation.UpdateHint();
        }

        private void HandleNumberKey(string key, NumberPresentation presentation, KeyEventArgs e)
        {
            if (!presentation.CanAdopt || presentation.Input.IsReadOnly || !presentation.Input.IsEnabled || Keyboard.Modifiers != ModifierKeys.None
                || !presentation.ShowsCandidate)
            {
                return;
            }

            if (e.Key == Key.Escape)
            {
                presentation.Dismissed = true;
                presentation.UpdateHint();
                e.Handled = true;
            }
            else if (e.Key == Key.Tab)
            {
                e.Handled = true;
                if (key is "FpsNumerator" or "FpsDenominator")
                {
                    // 片方に手動値があっても、プロジェクトの比を一組で採用する。
                    Set("FpsNumerator", media.FpsNumerator);
                    Set("FpsDenominator", media.FpsDenominator);
                }
                else
                {
                    Set(key, presentation.Candidate);
                }

                presentation.Input.CaretIndex = presentation.Input.Text.Length;
                Refresh();
            }
        }

        private void UpdateProjectNumber(string key, double? value, bool locked, bool enabled)
            => ShowNumber(key, FiniteNumber(value), locked, locked, enabled);

        private bool NumberIsBlank(string key) => string.IsNullOrWhiteSpace(Get<string>(key));
        private double? ReadOptionalNumber(string key) => NumberIsBlank(key) ? null : Get<double>(key);
        private long ReadVideoBitrate() => NumberIsBlank("Bitrate") ? WriterConfiguration.DefaultVideoBitrate : Bits("Bitrate");

        private void ShowNumber(string key, string candidate, bool separateFromDraft, bool locked, bool enabled, bool canAdopt = true)
        {
            var value = numberPresentations[key];
            if (value.SeparateFromDraft != separateFromDraft)
            {
                bool previous = updating;
                updating = true;
                try
                {
                    value.SeparateFromDraft = separateFromDraft;
                    if (separateFromDraft)
                    {
                        BindingOperations.ClearBinding(value.Input, TextBox.TextProperty);
                        value.Input.ClearValue(TextBox.TextProperty);
                    }
                    else
                    {
                        value.Input.SetBinding(TextBox.TextProperty, value.DraftBinding);
                    }
                }
                finally { updating = previous; }
            }
            value.CanAdopt = canAdopt;
            value.Input.IsReadOnly = locked;
            value.Input.IsEnabled = enabled && !locked;
            value.Candidate = candidate;
            value.UpdateHint();
        }

        private static string FiniteNumber(double? value)
            => value is double number && double.IsFinite(number) ? number.ToString("G", CultureInfo.InvariantCulture) : "";

        private void UpdateEncoderNumberHints()
        {
            bool gui = !commandOnlyActive, video = gui && Get<bool>("Video"), audio = gui && Get<bool>("Audio");
            string mode = Get<string>("QualityMode");
            bool bitrate = mode is "abr" or "vbr" or "cbr", vbr = mode == "vbr", vbv = mode is "vbr" or "cbr";
            long? target = null;
            if (video && vbv)
            {
                try
                {
                    target = ReadVideoBitrate();
                }
                catch (FormatException) { /* 未確定または無効なビットレートでは、自動プレビューを出さない。 */ }
            }

            string buffer = target is long bits && (!bitrateInputPending || NumberIsBlank("Bitrate"))
                ? (bits * 2 / 1000000m).ToString(CultureInfo.InvariantCulture) : "";
            ShowNumber("Vbv", buffer, false, false, video && vbv);
            ShowNumber("Crf", FiniteNumber(EncoderControl.DefaultQuality(Get<string>("EncodingMode"), Get<string>("Codec"))), false, false, video && !bitrate);
            ShowNumber("Bitrate", FiniteNumber(WriterConfiguration.DefaultVideoBitrate / 1000000d), false, false, video && bitrate);
            string maximum = target < WriterConfiguration.DefaultMaximumVideoBitrate
                ? FiniteNumber(WriterConfiguration.DefaultMaximumVideoBitrate / 1000000d) : "";
            ShowNumber("MaximumBitrate", maximum, false, false, video && vbr);
            ShowNumber("Gop", TextResource("EncoderAutomaticValue"), false, false, video, canAdopt: false);
            ShowNumber("BFrames", TextResource("EncoderAutomaticValue"), false, false, video, canAdopt: false);

            string codec = Get<string>("AudioCodec");
            int channels = Get<string>("AudioChannels") == "1" ? 1 : 2;
            ShowNumber("AudioBitrate", FiniteNumber(WriterAudioHistory.DefaultBitrate(codec, channels) / 1000d), false, false, audio && (codec is "aac" or "opus"));
            ShowNumber("AudioCompression", FiniteNumber(WriterConfiguration.DefaultAudioCompressionLevel), false, false, audio && codec == "flac");
        }
    }
}
