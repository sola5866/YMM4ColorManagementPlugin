namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    // 追従モードは null で保持し、実効色は同じシーンの設定から組み立てる。
    internal sealed record ProjectSceneColorSettings(ProjectRgbSelection Output, ProjectRgbSelection? TimelineColor,
        ProjectRgbSelection? Background, double SdrPlacementWhiteNits, double HdrTargetPeakNits)
    {
        internal static ProjectSceneColorSettings Capture(ProjectColorSettings settings) => new(
            settings.Output.Color.Copy(),
            settings.Timeline.FollowsOutput ? null : settings.Timeline.ExplicitColorSpace.ToSelection().Copy(),
            settings.Background.ColorSpaceMode == ProjectBackgroundColorSettings.FollowTimeline ? null : settings.Background.Color.Copy(),
            settings.DefaultSdrWhiteNits, settings.DefaultHdrPeakNits);

        internal void ApplyTo(ProjectColorSettings settings)
        {
            settings.Output.Color = Output.Copy();
            settings.DefaultSdrWhiteNits = SdrPlacementWhiteNits;
            settings.DefaultHdrPeakNits = HdrTargetPeakNits;
            settings.Timeline.ColorSpaceMode = TimelineColor is null
                ? ProjectTimelineColorSettings.FollowProjectOutput : ProjectTimelineColorSettings.ExplicitTimeline;
            settings.Timeline.ExplicitColorSpace = TimelineColor?.Copy().CreateColorSpace(SdrPlacementWhiteNits) ?? new();
            settings.Background = Background is { } color ? new() { Color = color.Copy() }
                : new() { ColorSpaceMode = ProjectBackgroundColorSettings.FollowTimeline };
        }

        internal ProjectSceneColorSettings Copy() => this with
        {
            Output = Output.Copy(),
            TimelineColor = TimelineColor?.Copy(),
            Background = Background?.Copy(),
        };

        internal static bool SameValues(ProjectSceneColorSettings? left, ProjectSceneColorSettings? right)
            => left is null || right is null ? left is null && right is null
                : left.SdrPlacementWhiteNits.Equals(right.SdrPlacementWhiteNits)
                && left.HdrTargetPeakNits.Equals(right.HdrTargetPeakNits)
                && ProjectRgbSelection.SameValues(left.Output, right.Output)
                && SameColor(left.TimelineColor, right.TimelineColor)
                && SameColor(left.Background, right.Background);

        private static bool SameColor(ProjectRgbSelection? left, ProjectRgbSelection? right)
            => left is null || right is null ? left is null && right is null : ProjectRgbSelection.SameValues(left, right);
    }
}
