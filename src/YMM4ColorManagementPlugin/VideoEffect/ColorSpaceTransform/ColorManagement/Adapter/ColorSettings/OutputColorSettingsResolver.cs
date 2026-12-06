// タイムラインへの出力にはプロジェクトの作業色を継承し、明示出力では選ばれた符号化と色の意味を解決する。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings
{
    internal static class OutputColorSettingsResolver
    {
        internal static (ColorEncodingPlan Program, ManagedEffectProcessingSemantics Semantics) Resolve(
            CstPlanningEndpoint plan, ColorEncoding project,
            ManagedEffectProcessingSemantics projectSemantics, ColorEncodingResolver encodings, double? projectWhiteNits = null)
        {
            var destinationSemantics = projectSemantics;
            ColorEncodingPlan outputProgram;
            if (plan.TimelineOutput)
            {
                outputProgram = encodings.Compile(project);
            }
            else
            {
                var choice = plan.ChooseOutput(projectSemantics.ReferenceWhiteNits, projectWhiteNits);
                var destination = new ColorEncodingChoice(choice.Gamut, choice.Transfer, choice.Gamma,
                    choice.Scene ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                    choice.White, choice.Peak, choice.HlgGamma);
                outputProgram = encodings.CompileChoice(destination);
                destinationSemantics = destination.Semantics;
            }
            return (outputProgram, destinationSemantics);
        }

        internal static (ColorEncodingPlan Program, ManagedEffectProcessingSemantics Semantics) ResolveForEditor(
            CstManagedState item, ManagedEffectProjectColorContext project)
        {
            var plan = item.Planning;
            if (plan.TimelineOutput)
            {
                RequireWorking(project);
                return Resolve(plan, project.WorkingEncoding!, project.WorkingSemantics!,
                    new ColorEncodingResolver(project.WorkingDefinitions!, null), project.SdrWhiteNits);
            }
            return Resolve(plan, project.Encoding, project.Semantics,
                new ColorEncodingResolver(ColorEncodingResolver.BuiltInView, null), project.SdrWhiteNits);
        }
        internal static void RequireWorking(ManagedEffectProjectColorContext? project)
        {
            if (project is not { ProcessingGeneration: > 0, WorkingEncoding: not null, WorkingSemantics: not null, WorkingDefinitions: not null })
            {
                throw new NotSupportedException("cst-timeline-context-unavailable");
            }
        }

    }

}
