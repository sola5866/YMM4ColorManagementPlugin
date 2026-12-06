// 更新 ID、描画範囲、作業 RGB の形式を検証してから、観測済みの表示先に対する同じ更新の提示計画を作る。
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.Connection;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;

namespace YMM4ColorManagementPlugin.Preview.Planning
{
    internal static class ManagedPreviewPlanning
    {
        internal static readonly ManagedPreviewPlanner Resolve = ResolveFrame;

        private static PreviewDisplayFeature ResolveFrame(object observation,
            (string Profile, double White, double Peak, bool Working, bool MustNotReExpand, string Fingerprint,
                double ContentPeak, bool Appearance, bool Icc, bool Direct, int Width, int Height) frame,
            ManagedPreviewFrameUpdate update,
            (string Method, double Peak, long Generation) tone,
            (bool Transport, bool Delivery, bool FormatKnown, string Generation, bool BaseApplies, bool DirectAvailable) target)
        {
            var (id, color, drawing) = update;
            if (id.Host <= 0 || id.Root <= 0 || id.Source <= 0 || id.Generation <= 0 || id.Sequence < 0 ||
                !float.IsFinite(drawing.Left) || !float.IsFinite(drawing.Top) || !float.IsFinite(drawing.Right) ||
                !float.IsFinite(drawing.Bottom) || drawing.Left > drawing.Right || drawing.Top > drawing.Bottom)
            {
                throw new ArgumentException("The accepted preview frame has invalid update or drawing bounds.", nameof(update));
            }

            if (color.Format != "Rgba32Float" || color.Matrix != "IdentityRgb" || color.Range != "FloatUnbounded" ||
                color.Luminance != "Absolute" || color.Unit is not > 0)
            {
                throw new NotSupportedException("The accepted preview frame does not carry an absolute working RGB signal.");
            }

            var display = PreviewDisplayRoutePlanner.Resolve((WindowsDisplayObservation)observation);
            var plan = WindowsDisplayFramePlanResolver.Resolve(
                new(frame.Profile, frame.White, frame.Peak, frame.Working, frame.MustNotReExpand, frame.Fingerprint,
                    frame.ContentPeak, frame.Appearance, frame.Icc, frame.Direct, frame.Width, frame.Height, update),
                new PreviewToneMappingState(tone.Method, tone.Peak, tone.Generation),
                display, target.Transport, target.Delivery, target.FormatKnown, target.Generation,
                target.BaseApplies, target.DirectAvailable);
            return ManagedPreviewPlanTransport.Pack(plan, update);
        }
    }
}
