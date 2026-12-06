using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState : IVideoEffectPreviewInputObserver
    {
        void IVideoEffectPreviewInputObserver.OnPreviewInputs(FrameStamp preview, long placementRevision,
            IReadOnlyList<VideoEffectPreviewInput> inputs)
        {
            if (inputs.Count == 0)
            {
                ClearAbsentFaceInput(placementRevision, preview);
                return;
            }

            // 顔や音声に付けた同じエフェクトが、一つのフレームで複数のキャラクターに適用されることがある。
            // キャラクターごとの処理条件は CST の編集画面が扱う。
            if (inputs.Count == 1)
            {
                var input = inputs[0];
                var basis = ColorSpaceTransformFeature.DescribeProject(input.Project);
                var interpretation = input.ColorState.InputInterpretation.ResolveProjectBasis(basis);
                ObserveUpdate(basis, interpretation, input.Project.InputSdrWhiteNits, basis.WorkingEncoding,
                    input.ColorState.ProcessingEncoding, input.ColorState.ProcessingSemantics, basis.WorkingSemantics,
                    placementRevision, preview, input.Definitions, input.IccProfile);
                return;
            }

            var ordered = inputs.OrderBy(input => input.ColorState.InputInterpretation.Sources.FirstOrDefault()?.SourceId,
                StringComparer.Ordinal).ToArray();
            var first = ordered[0];
            var project = ColorSpaceTransformFeature.DescribeProject(first.Project);
            var merged = ManagedInputInterpretation.Merge(ordered.Select(input => input.ColorState.InputInterpretation
                .ResolveProjectBasis(ColorSpaceTransformFeature.DescribeProject(input.Project))));
            double? white = ordered.All(input => input.Project.InputSdrWhiteNits == first.Project.InputSdrWhiteNits)
                ? first.Project.InputSdrWhiteNits : null;
            var mixedIcc = ordered.Any(input => !Equals(input.IccProfile, first.IccProfile));
            ObserveUpdate(project, merged, white, project.WorkingEncoding, merged.CurrentEncoding,
                merged.CurrentSemantics, project.WorkingSemantics, placementRevision, preview, first.Definitions, mixedIcc ? null : first.IccProfile, mixedIcc);
        }
    }
}
