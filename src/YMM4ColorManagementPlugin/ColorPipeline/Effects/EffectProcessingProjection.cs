using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.ColorPipeline.Input.Placement;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Effects
{
    /// <summary>プロジェクトのエフェクト設定から、資源を伴わない処理意図を作ります。
    /// 画素を誰が扱えるかと素材の内容は別々に扱います。フレームの復号と発行は呼び出し側が行います。</summary>
    internal sealed class EffectProcessingProjection
    {
        private static readonly ConditionalWeakTable<ManagedEffectProjectColorContext, ProjectColorContext> frameContexts = new();
        private EffectProcessingProjection(ResolvedRgbEncodingPlan resolved, ManagedEffectProcessingSemantics semantics)
        {
            Resolved = resolved;
            Encoding = ColorEncoding.FromProgram(resolved.Plan);
            Semantics = semantics;
        }
        internal ResolvedRgbEncodingPlan Resolved
        {
            get;
        }
        internal ColorEncoding Encoding
        {
            get;
        }
        internal ManagedEffectProcessingSemantics Semantics
        {
            get;
        }

        internal static EffectProcessingProjection FromProjectOutput(ProjectColorSettings settings, IColorDefinitionView definitions, ColorEncodingPlanCache? cache = null) => CreateOutput(settings, definitions, cache);

        internal static EffectProcessingProjection FromProject(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(definitions);
            var snapshot = ProjectColorSettingsNormalizer.Normalize(ProjectColorSettingsNormalizer.Clone(settings, includeScenes: false));
            var working = snapshot.ResolveTimelineColorSpace(definitions);
            var encoding = working.CaptureEncoding(definitions);
            var semantics = new ManagedEffectProcessingSemantics(working.ReferenceKind == "scene-referred" ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                working.ReferenceWhiteNits, working.NominalPeakNits);
            return new(ResolvedRgbEncodingPlan.Create(definitions.View, encoding.Definition!, encoding.Parameters,
                semantics.ReferenceWhiteNits, semantics.NominalPeakNits, requireInverse: true), semantics);
        }
        internal static ManagedEffectProjectColorContext CaptureProjectOutput(ProjectColorSettings settings, ProjectColorDefinitionSnapshot definitions, HostObjectId project)
        {
            var projection = CreateOutput(settings, definitions.View);
            var snapshot = ProjectColorSettingsNormalizer.Normalize(ProjectColorSettingsNormalizer.Clone(settings, includeScenes: false));
            var processing = snapshot.Timeline;
            var working = snapshot.SelectTimelineColorSpace();
            var workingSemantics = new ManagedEffectProcessingSemantics(working.ReferenceKind == "scene-referred" ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred, working.ReferenceWhiteNits, working.NominalPeakNits);
            var workingColor = working.ResolvePrepared(definitions).FreezeActual(workingSemantics.ReferenceKind);
            var outputColor = projection.Resolved.FreezeActual(projection.Semantics.ReferenceKind);
            var frameProject = new ProjectColorContext(project, processing.Generation, snapshot.OutputIntentGeneration, workingColor,
                new(snapshot.DefaultOutputProfile, snapshot.OutputWhiteNits, snapshot.OutputHdrPeakNits),
                snapshot.DefaultSdrWhiteNits, outputColor, snapshot.DefaultHdrPeakNits);
            var context = new ManagedEffectProjectColorContext(project, snapshot.OutputIntentGeneration, projection.Encoding, projection.Semantics, snapshot.OutputWhiteNits)
            {
                OutputColorSpaceId = snapshot.DefaultOutputProfile,
                InputSdrWhiteNits = snapshot.DefaultSdrWhiteNits,
                HdrPeakNits = snapshot.OutputHdrPeakNits,
                TimelineHdrTargetPeakNits = snapshot.DefaultHdrPeakNits,
                ProcessingGeneration = processing.Generation,
                WorkingEncoding = workingColor.Encoding,
                WorkingSemantics = workingSemantics,
                WorkingDefinitions = definitions.View,
            };
            frameContexts.Add(context, frameProject);
            return context;
        }

        internal static ProjectColorContext? GetFrameColorContext(ManagedEffectProjectColorContext context)
            => frameContexts.TryGetValue(context, out var prepared) ? prepared : null;
        private static EffectProcessingProjection CreateOutput(ProjectColorSettings settings, IColorDefinitionView definitions, ColorEncodingPlanCache? cache = null)
        {
            var value = ProjectOutputIntent.ResolveColor(settings, definitions, cache);
            return new(value.Resolved, value.Semantics);
        }

        internal EffectColorState WithAcceptedContent(ManagedEffectContentState content, MappingHistorySummary history, long contextGeneration,
            ManagedInputInterpretation? inputInterpretation = null)
        {
            ArgumentNullException.ThrowIfNull(content);
            ArgumentNullException.ThrowIfNull(history);
            return new(Encoding, content, history, contextGeneration, Semantics, inputInterpretation ?? ManagedInputInterpretation.Unavailable);
        }
        internal static ResolvedRgbEncodingPlan ResolveAccepted(EffectColorState accepted, IColorDefinitionView definitions, ColorEncodingPlanCache? cache = null)
        {
            ArgumentNullException.ThrowIfNull(accepted);
            ArgumentNullException.ThrowIfNull(definitions);
            var encoding = accepted.ProcessingEncoding;
            if (encoding.IsCanonical)
            {
                return ResolvedRgbEncodingPlan.Create(definitions,
                SharedColorPresetCatalog.GetBuiltIn().GetDocument("bt2020-d65-linear").Reference(DefinitionScope.Catalog), new(), 100, 10000);
            }

            if (encoding.Definition is null || accepted.ProcessingSemantics is not { ReferenceKind: not EffectReferenceKind.OpaqueLegacyCodeValue } semantics)
            {
                throw new NotSupportedException("Accepted ordinary processing needs explicit encoding and luminance semantics.");
            }

            return cache?.Prepare(definitions, encoding.Definition, encoding.Parameters, semantics.ReferenceWhiteNits, semantics.NominalPeakNits)
                ?? ResolvedRgbEncodingPlan.Create(definitions, encoding.Definition, encoding.Parameters, semantics.ReferenceWhiteNits, semantics.NominalPeakNits, requireInverse: true);
        }
    }
}
