using YMM4ColorManagementPlugin.ColorPipeline.Projects;

namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Placement
{
    // 入力を配置する輝度だけを扱う。モニター、Writer、エフェクトの実行には依存しない。
    internal sealed record InputPlacementPlan
    {
        private InputPlacementPlan(double white, double peak, double gamma)
        {
            SdrWhiteNits = white;
            HlgPeakNits = peak;
            HlgGamma = gamma;
        }
        internal double SdrWhiteNits
        {
            get;
        }
        internal double HlgPeakNits
        {
            get;
        }
        internal double HlgGamma
        {
            get;
        }
        internal bool IsHlgIdentity => HlgPeakNits == 1000 && HlgGamma == 1.2;

        internal static InputPlacementPlan Create(double white, double peak)
        {
            if (!double.IsFinite(white) || white is < 1 or > 1000)
            {
                throw new ArgumentOutOfRangeException(nameof(white));
            }

            if (!double.IsFinite(peak) || peak < 1 || peak > 10000)
            {
                throw new ArgumentOutOfRangeException(nameof(peak));
            }

            var gamma = 1.2 + 0.42 * Math.Log10(peak / 1000);
            if (gamma <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(peak));
            }

            return new(white, peak, gamma);
        }

        internal static InputPlacementPlan FromProject(ProjectColorSettings project)
        {
            ArgumentNullException.ThrowIfNull(project);
            var snapshot = ProjectColorSettingsNormalizer.Normalize(ProjectColorSettingsNormalizer.Clone(project, includeScenes: false));
            return Create(snapshot.DefaultSdrWhiteNits, 1000);
        }
    }
}
