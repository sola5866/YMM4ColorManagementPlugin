using YMM4ColorManagementPlugin.Preview.FrameInputs;
using System.Numerics;

namespace YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc
{
    internal static class WindowsProjectPreviewAppearanceResolver
    {
        public static ProjectPreviewAppearancePlan Resolve(
            bool featureEnabled,
            WindowsProjectColorSettings project,
            WindowsTimelineFrameColorState? timeline)
        {
            ArgumentNullException.ThrowIfNull(project);
            var composite = timeline?.CompositeState;
            var gamut = WindowsInputMappingResolver.ParseProfile(project.DefaultOutputProfile) is
                ColorProfileId.SdrBt709 or ColorProfileId.Srgb
                    ? ProjectPreviewPixelGamut.LinearBt709
                    : ProjectPreviewPixelGamut.LinearBt2020;
            var canonical = composite?.IsWorkingRgb == true;
            var apply = featureEnabled && canonical;
            // 作業 RGB の入力は、100 nit を信号値 1 とする単位でプロジェクトの SDR 白に配置済み。
            // SDR・HDR のどちらのプロジェクトでも、クリップ前に表示の相対白を基準とする値へ戻す。
            var scale = apply
                ? (float)Math.Clamp(project.DefaultSdrWhiteNits / 100d, 0.01, 100)
                : 1f;
            var fingerprint = composite?.ContentFingerprint ?? "unavailable";
            return new ProjectPreviewAppearancePlan(
                apply,
                apply ? gamut : ProjectPreviewPixelGamut.LinearBt2020,
                scale,
                string.Join("|", project.DefaultOutputProfile, project.DefaultSdrWhiteNits, project.DefaultHdrPeakNits, fingerprint),
                !canonical ? "timeline-composite-not-canonical" : !featureEnabled ? "appearance-disabled" : "project-appearance",
                project.DefaultSdrWhiteNits,
                "WindowsDisplay",
                fingerprint,
                apply && scale > 1);
        }

        public static Vector4 TransformPremultiplied(Vector4 input, ProjectPreviewAppearancePlan plan)
        {
            if (!plan.ApplyPixels)
            {
                return input;
            }

            var rgb = new Vector3(input.X, input.Y, input.Z) / plan.SceneWhiteScale;
            if (plan.OutputGamut == ProjectPreviewPixelGamut.LinearBt709)
            {
                rgb = new Vector3(1.6605f * rgb.X - 0.5876f * rgb.Y - 0.0728f * rgb.Z,
                    -0.1246f * rgb.X + 1.1329f * rgb.Y - 0.0083f * rgb.Z, -0.0182f * rgb.X - 0.1006f * rgb.Y + 1.1187f * rgb.Z);
            }

            return new Vector4(rgb, input.W);
        }
    }
}
