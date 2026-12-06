// 同梱 CST のカラーマネジメント処理器を標準処理器に接続し、設置先のプロジェクト条件を更新する。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin.Effects;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter
{
    internal sealed class ColorSpaceTransformFeature
    {
        private static readonly ConditionalWeakTable<ProjectColorContext, ManagedEffectProjectColorContext> projectColors = new();

        public bool RequiresCompletedInputForFirstUpdate => true;

        public IVideoEffectProcessor CreateVideoEffect(IVideoEffect effect,
            IGraphicsDevicesAndContext devices, IVideoEffectProcessor standard, bool commonTransformAvailable = true)
        {
            var state = CstManagedState.For(effect);
            state.RequireCommonTransform(commonTransformAvailable);
            var processor = new CstStandardProcessorEndpoint(standard);
            return new ColorSpaceTransformVideoEffectProcessor(state, devices, processor);
        }

        internal bool MayChangeOutput(string propertyName) => CstEditableProperties.Names.Contains(propertyName);

        internal void NotifyPlacement(object effect, VideoEffectPlacementContext? placement)
            => NotifyProjectColorContext(effect, placement?.Project, placement?.HasWorkingInput ?? false,
                placement?.Revision ?? 0, placement?.IncludesFacePlacement ?? false,
                placement?.KnownInputColor, placement?.HasMixedTimelineSettings ?? false);

        internal void NotifyProjectColorContext(object effect, ProjectColorContext? context, bool hasWorkingInput = false,
            long placementRevision = 0, bool isFace = false, RgbColorDescription? knownInput = null, bool mixedTimeline = false)
        {
            var state = CstManagedState.For(effect);
            if (context is null)
            {
                state.DetachProject();
                return;
            }
            state.ObserveProject(DescribeProject(context),
                placementRevision: placementRevision, hasWorkingInput: hasWorkingInput, isFace: isFace,
                knownInput: knownInput, mixedTimeline: mixedTimeline);
        }

        internal static ManagedEffectProjectColorContext DescribeProject(ProjectColorContext snapshot)
            => projectColors.GetValue(snapshot, static context =>
            {
                var working = context.WorkingColor;
                var output = context.OutputRgbColor ?? working;
                return new(context.Project, context.OutputGeneration, output.Encoding, Describe(output), context.OutputColor.ReferenceWhiteNits)
                {
                    ProcessingGeneration = context.ProcessingGeneration,
                    HdrPeakNits = context.OutputColor.PeakLuminanceNits,
                    InputSdrWhiteNits = context.InputSdrWhiteNits,
                    TimelineHdrTargetPeakNits = context.TimelineHdrTargetPeakNits,
                    WorkingEncoding = working.Encoding,
                    WorkingSemantics = Describe(working),
                    WorkingDefinitions = working.Definitions
                };
            });

        internal static ManagedEffectProcessingSemantics Describe(RgbColorDescription color)
            => new(color.Semantics.ReferenceKind, color.Pixels.ReferenceWhite, color.Pixels.NominalPeak);
    }
}
