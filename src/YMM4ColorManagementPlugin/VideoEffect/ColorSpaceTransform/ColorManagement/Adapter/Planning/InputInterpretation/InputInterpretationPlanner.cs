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

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Planning.InputInterpretation
{
    internal static class InputInterpretationPlanner
    {
        internal static InputInterpretationPlan Resolve(CstPlanningEndpoint plan, EffectColorState current,
            ManagedInputInterpretation inputInterpretation, ColorEncodingResolver encodings, CstInputFacts facts, CstScenePlacement? scene)
        {
            ColorEncodingPlan? encodeCurrent = null, decodeSelected = null;
            var content = current.Content;
            var interpretation = inputInterpretation;
            ManagedEffectProcessingSemantics? encodeSemantics = null, decodeSemantics = null;
            ResolvedRgbEncodingPlan? preparedEncode = null, preparedDecode = null;
            if (!plan.InheritInput)
            {
                if (interpretation.Availability != InputInterpretationAvailability.Available)
                {
                    throw new NotSupportedException("cst-source-interpretation-unavailable");
                }

                var inherited = interpretation.CurrentEncoding!;
                var inheritedSemantics = interpretation.CurrentSemantics!;
                // 手動指定した色定義で、受け取った RGB 値をそのまま復号する。
                {
                    var encoding = plan.ChooseInput(facts, scene);
                    var selected = new ColorEncodingChoice(encoding.Gamut, encoding.Transfer, encoding.Gamma,
                        encoding.Scene ? EffectReferenceKind.SceneReferred : EffectReferenceKind.DisplayReferred,
                        encoding.White, encoding.Peak, encoding.HlgGamma)
                    {
                        SceneUnitNits = encoding.SceneUnitNits
                    };
                    var choice = encodings.Choice(selected);
                    var selectedEncoding = new ColorEncoding(choice.Reference, choice.Parameters);
                    if (!inherited.Equals(selectedEncoding) || inheritedSemantics.ReferenceKind != selected.Semantics.ReferenceKind
                        || inheritedSemantics.ReferenceWhiteNits != selected.ReferenceWhiteNits || inheritedSemantics.NominalPeakNits != selected.NominalPeakNits)
                    {
                        encodeSemantics = inheritedSemantics;
                        decodeSemantics = selected.Semantics;
                        preparedDecode = encodings.Prepare(selectedEncoding, decodeSemantics);
                        decodeSelected = preparedDecode?.Plan ?? encodings.CompileChoice(selected);
                        interpretation = interpretation.Reinterpret(selectedEncoding, selected.Semantics);
                        content = new(current.Content.Fingerprint + "/source-reinterpret",
                            selectedEncoding, false, checked(current.Content.Generation + 1), new(selected.ReferenceWhiteNits, selected.NominalPeakNits));
                    }
                    else
                    {
                        // いま使わない数値の選択肢も検証する。
                        _ = encodings.CompileChoice(selected);
                    }
                }
            }
            return new(encodeCurrent, decodeSelected, content, interpretation,
                encodeSemantics, decodeSemantics, preparedEncode, preparedDecode);
        }

    }

}
