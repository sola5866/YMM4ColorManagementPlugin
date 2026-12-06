using System.Globalization;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.Localization;

namespace YMM4ColorManagementPlugin.Integration.Tools.ProjectColorSettings
{
    public sealed partial class ProjectColorSettingsViewModel
    {
        public sealed record ColorOption(string Value, string DisplayName);

        private const string Follow = "follow";
        private const string Saved = "saved";
        private static readonly (string Gamut, string Transfer, Func<string> Label)[] presets =
        [
            ("bt709-d65", "srgb", () => IntegrationResources.BackgroundSrgb),
            ("bt709-d65", "gamma-2.4", () => IntegrationResources.ProjectColorSpaceBt709Gamma24),
            ("bt2020-d65", "gamma-2.4", () => IntegrationResources.ProjectColorSpaceBt2020Gamma24),
            ("bt2020-d65", "hlg", () => IntegrationResources.ProjectColorSpaceHlg),
            ("bt2020-d65", "pq", () => IntegrationResources.ProjectColorSpacePq),
            ("bt2020-d65", "linear", () => IntegrationResources.ProjectColorSpaceLinear),
        ];
        private sealed record SceneInput(string? White = null, string? Peak = null)
        {
            internal string? ErrorField => White is not null && !TryNumber(White, 1000, out _) ? IntegrationResources.SdrReferenceWhiteLabel
                : Peak is not null && !TryNumber(Peak, 10000, out _) ? IntegrationResources.ProjectToneMappingPeakLabel : null;
            internal bool Invalid => ErrorField is not null;
        }

        private static readonly ProjectSceneColorSettings initial = ProjectSceneColorSettings.Capture(new());
        private ProjectSceneColorSettings Draft => selected is { } scene && context is { } edit
            ? edit.Draft.SceneValue(scene.ID) : initial;
        private bool HasInvalidInputs => texts.Values.Any(value => value.Invalid);

        public IReadOnlyList<ColorOption> OutputOptions => ColorOptions(Draft.Output, null);
        public IReadOnlyList<ColorOption> TimelineOptions => ColorOptions(Draft.TimelineColor, IntegrationResources.ProjectFollowOutput);
        public IReadOnlyList<ColorOption> BackgroundOptions => ColorOptions(Draft.Background, IntegrationResources.ProjectFollowTimeline);
        public string OutputEncodingId
        {
            get => SelectedPreset(Draft.Output);
            set => ChangeColor(value, allowFollow: false, (scene, color) => scene with { Output = color! });
        }
        public string TimelineColorSpace
        {
            get => SelectedPreset(Draft.TimelineColor);
            set => ChangeColor(value, allowFollow: true, (scene, color) => scene with { TimelineColor = color });
        }
        public string BackgroundColorSpace
        {
            get => SelectedPreset(Draft.Background);
            set => ChangeColor(value, allowFollow: true, (scene, color) => scene with { Background = color });
        }

        public string SdrReferenceWhiteText
        {
            get => InputText.White ?? Draft.SdrPlacementWhiteNits.ToString(CultureInfo.CurrentCulture);
            set => ChangeNumber(value, true);
        }
        public string ToneMappingTargetPeakText
        {
            get => InputText.Peak ?? Draft.HdrTargetPeakNits.ToString(CultureInfo.CurrentCulture);
            set => ChangeNumber(value, false);
        }

        private SceneInput InputText => selected is { } scene && texts.TryGetValue(scene, out var value) ? value : new();
        private static string Id((string Gamut, string Transfer, Func<string> Label) preset) => preset.Gamut + "-" + preset.Transfer;
        private static string SelectedPreset(ProjectRgbSelection? color)
            => color is null ? Follow : color.Parameters is null && presets.Any(preset => Id(preset) == color.EncodingId) ? color.EncodingId : Saved;

        private static IReadOnlyList<ColorOption> ColorOptions(ProjectRgbSelection? current, string? follow)
        {
            var choices = new List<ColorOption>();
            if (follow is not null)
            {
                choices.Add(new(Follow, follow));
            }

            choices.AddRange(presets.Where(preset => follow is not null || preset.Transfer != "linear")
                .Select(preset => new ColorOption(Id(preset), preset.Label())));
            if (current is not null && !choices.Any(option => option.Value == SelectedPreset(current)))
            {
                choices.Add(new(SelectedPreset(current), IntegrationResources.ProjectSavedColorSpace));
            }

            return choices;
        }

        private void ChangeColor(string? choice, bool allowFollow,
            Func<ProjectSceneColorSettings, ProjectRgbSelection?, ProjectSceneColorSettings> change)
        {
            if (choice is null or Saved || selected is not { } scene || context is null)
            {
                return;
            }

            var preset = presets.FirstOrDefault(candidate => Id(candidate) == choice);
            if (preset.Gamut is null && (choice != Follow || !allowFollow))
            {
                return;
            }

            var next = change(Draft, preset.Gamut is null ? null : new(preset.Gamut, preset.Transfer));
            if (!ProjectSceneColorSettings.SameValues(next, Draft))
            {
                context.EditScene(scene, next);
                OnPropertyChanged(nameof(CanDiscardChanges));
            }
        }

        private void ChangeNumber(string text, bool white)
        {
            if (selected is not { } scene || context is null)
            {
                return;
            }

            texts[scene] = white ? InputText with { White = text } : InputText with { Peak = text };
            if (TryNumber(text, white ? 1000 : 10000, out var number))
            {
                context.EditScene(scene, white ? Draft with { SdrPlacementWhiteNits = number } : Draft with { HdrTargetPeakNits = number });
            }
            OnPropertyChanged(nameof(CanDiscardChanges));
        }

        private static bool TryNumber(string text, double maximum, out double number)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out number)
                && number >= 1 && number <= maximum;

        private void NotifyScene()
        {
            foreach (var name in new[]
            {
                nameof(SelectedScene), nameof(OutputOptions), nameof(TimelineOptions), nameof(BackgroundOptions),
                nameof(OutputEncodingId), nameof(TimelineColorSpace), nameof(BackgroundColorSpace),
                nameof(SdrReferenceWhiteText), nameof(ToneMappingTargetPeakText), nameof(IsAvailable), nameof(CanDiscardChanges),
                nameof(StatusText), nameof(HasStatusText),
            })
            {
                OnPropertyChanged(name);
            }
        }
    }
}
