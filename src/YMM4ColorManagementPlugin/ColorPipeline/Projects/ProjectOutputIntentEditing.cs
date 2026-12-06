using System.IO;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    // 編集値の組み立てだけを扱う。エディター、プロジェクトの関連付け、ストアの可変状態は保持しない。
    internal static class ProjectOutputIntentEditing
    {
        internal static ProjectOutputIntent FreezeValidated(ProjectOutputIntent draft)
        {
            var candidate = new ProjectOutputIntent
            {
                OutputProfile = draft.OutputProfile,
                OutputColor = draft.OutputColor?.Copy(),
                SettingsReadError = draft.SettingsReadError,
                Background = draft.Background with { },
                SdrReferenceWhiteNits = draft.SdrReferenceWhiteNits,
                HdrTargetPeakNits = draft.HdrTargetPeakNits,
                Generation = draft.Generation
            };
            if (candidate.OutputColor is null && candidate.OutputProfile is not ("sdr-bt709" or "sdr-bt2020" or "srgb" or "hdr-bt2100-pq" or "hdr-bt2100-hlg")
                || !double.IsFinite(candidate.SdrReferenceWhiteNits) || candidate.SdrReferenceWhiteNits is < 1 or > 1000
                || !double.IsFinite(candidate.HdrTargetPeakNits) || candidate.HdrTargetPeakNits < 1 || candidate.HdrTargetPeakNits > 10000)
            {
                throw new InvalidDataException("project-output-editor-values");
            }

            candidate.Background.Validate();
            return candidate;
        }
        internal static ProjectOutputIntent Capture(ProjectColorSettings settings)
        {
            return new ProjectOutputIntent
            {
                OutputProfile = settings.DefaultOutputProfile,
                OutputColor = settings.Output.Color.Copy(),
                SettingsReadError = settings.SettingsReadError,
                Background = settings.Background with { },
                SdrReferenceWhiteNits = settings.DefaultSdrWhiteNits,
                HdrTargetPeakNits = settings.DefaultHdrPeakNits,
                Generation = settings.OutputIntentGeneration,
            };
        }

        internal static ProjectColorSettings Apply(ProjectColorSettings settings, ProjectOutputIntent draft)
        {
            var processing = settings.Timeline.Clone();
            processing.SdrPlacementWhiteNits = draft.SdrReferenceWhiteNits;
            processing.ToneMappingPeakNits = draft.HdrTargetPeakNits;
            return Apply(settings, draft, processing);
        }

        internal static ProjectColorSettings Apply(ProjectColorSettings settings, ProjectOutputIntent draft, ProjectTimelineColorSettings processing)
        {
            var candidate = ProjectColorSettingsNormalizer.Clone(settings);
            candidate.Timeline = processing.Clone();
            if (draft.OutputColor is { } color)
            {
                candidate.Output.Color = color.Copy();
            }
            else
            {
                candidate.DefaultOutputProfile = draft.OutputProfile;
            }
            candidate.SettingsReadError = draft.SettingsReadError;
            candidate.Background = draft.Background with
            {
            };

            candidate = ProjectColorSettingsNormalizer.Normalize(candidate);
            return candidate;
        }

        internal static bool EqualsProjectColor(ProjectColorSettings left, ProjectColorSettings right) =>
            Equals(left, right) && ProjectTimelineColorSettings.SameValues(left.Timeline, right.Timeline)
                && ProjectColorSettings.SameScenes(left, right);

        internal static bool Equals(ProjectColorSettings left, ProjectColorSettings right) =>
            ProjectRgbSelection.SameValues(left.Output.Color, right.Output.Color)
            && ProjectBackgroundColorSettings.SameValues(left.Background, right.Background)
            && left.SettingsReadError == right.SettingsReadError
            && left.DefaultSdrWhiteNits.Equals(right.DefaultSdrWhiteNits)
            && left.DefaultHdrPeakNits.Equals(right.DefaultHdrPeakNits);
    }

}
