using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Planning.InputInterpretation;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Planning
{
    // 本体が選んだ計画を SDK の色記述と GPU 実行用の値に変換する。
    internal static class ColorSpaceTransformPlanner
    {
        // 数値パラメーターだけでは、処理中の RGB が持つ色の意味を決められない。
        // 特に PQ では、呼び出し側でプロジェクトの符号化と明示の処理上の色の意味を同時に確定する。
        internal static ColorSpaceTransformPlan Resolve(object model,
            EffectColorState current, ColorEncoding? project,
            ManagedEffectProcessingSemantics? projectSemantics, IColorDefinitionView definitions,
            MobiusToneMappingPlan? toneOverride = null, bool useToneOverride = false, double? projectInputWhiteNits = null, ManagedEffectProjectColorContext? projectOutput = null,
            ColorEncodingPlanCache? numericCache = null, bool receivedRgb = true, DirectXRgbMappingPreparation? rgbPrograms = null)
        {
            var item = CstManagedState.For(model);
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(definitions);
            var plan = item.Planning;
            if (!plan.MapsAreSupported)
            {
                throw new NotSupportedException("cst-mapping-not-yet-supported");
            }
            // 明示したシーン配置は、トーン処理を省略する場合も確定する。
            var inputInterpretation = current.InputInterpretation.ResolveProjectBasis(projectOutput);
            var tone = useToneOverride ? toneOverride : plan.ManualTone();
            var encodings = new ColorEncodingResolver(definitions, numericCache);
            if (projectOutput is not null)
            {
                project = projectOutput.Encoding;
                projectSemantics = projectOutput.Semantics;
                projectInputWhiteNits = projectOutput.InputSdrWhiteNits ?? projectOutput.SdrWhiteNits;
            }
            var scene = plan.PlaceScene(inputInterpretation.CurrentSemantics?.ReferenceWhiteNits, projectInputWhiteNits);
            if (plan.TimelineOutput && !item.PreserveInputEncoding)
            {
                OutputColorSettingsResolver.RequireWorking(projectOutput);
                project = projectOutput!.WorkingEncoding;
                projectSemantics = projectOutput.WorkingSemantics;
            }
            var (outputProgram, outputEncoding, destinationSemantics) = ResolveOutput();
            var outputTransfer = encodings.Basis(outputEncoding, destinationSemantics, false).TransferId;
            double ReadOutputPeak() => item.PreserveInputEncoding
                ? item.MappingOutputPeak(outputEncoding, destinationSemantics, inputInterpretation, projectOutput, definitions)
                : plan.OutputPeak((outputTransfer, destinationSemantics.ReferenceWhiteNits,
                    destinationSemantics.NominalPeakNits, projectOutput?.HdrPeakNits, projectOutput?.TimelineHdrTargetPeakNits));
            if (!useToneOverride && plan.AutomaticTone)
            {
                tone = plan.AutomaticToneFor(ReadOutputPeak, () => plan.InputPeak(
                    item.InputFacts(inputInterpretation, projectInputWhiteNits, describeTransfer: plan.InheritInput), scene));
            }

            var gamut = plan.Gamut(tone) is { } gamutPlan
                ? GamutMappingPlan.Create(gamutPlan.Mode, gamutPlan.StartPercent, gamutPlan.RelativePeak,
                    outputProgram.CanonicalToRgb.Values, outputProgram.RgbToCanonical.Values)
                : null;
            var lut = plan.Lut is { } lutChoice ? CstToneLutPlan.Load(lutChoice, projectInputWhiteNits ?? 100) : null;
            var mapping = tone is null && gamut is null && lut is null ? null
                : rgbPrograms?.Prepare(outputProgram, tone, gamut, lut?.Mapping)
                    ?? DirectXRgbMapping.FromPrepared(outputProgram, tone, gamut, lut?.Mapping);

            var input = InputInterpretationPlanner.Resolve(plan, current, inputInterpretation, encodings,
                item.InputFacts(inputInterpretation, projectInputWhiteNits), scene);
            var (content, history, interpretation) = ApplyToneMetadata(current, input, tone, outputProgram, lut);
            if (gamut is not null)
            {
                interpretation = interpretation.MarkModified();
                var gamutId = FormattableString.Invariant($"cst-gamut-v1/{gamut.Mode}/{gamut.Start:R}/{gamut.Peak:R}/{outputProgram.DescribePreparation()}");
                content = new(content.Fingerprint + "/" + gamutId, ColorEncoding.Canonical, false,
                    checked(content.Generation + 1), content.Luminance is { } l ? new(l.ReferenceWhiteNits, l.NominalPeakNits) : null);
                history = new([.. history.MappingIds, gamutId], history.Fingerprint + "/" + gamutId);
            }
            if (!item.PreserveInputEncoding)
            {
                var effectWhite = !plan.TimelineOutput && CstColorDefinitions.HasRole(outputTransfer, CstTransferRole.ReferenceWhite)
                    ? destinationSemantics.ReferenceWhiteNits : (double?)null;
                interpretation = interpretation.WithEffectOutputBasis(outputEncoding, destinationSemantics, effectWhite);
                double? referencePeak;
                try
                {
                    referencePeak = lut is null ? ReadOutputPeak() : lut.WhiteNits;
                }
                catch (ArgumentException error) when (error.Message == "cst-auto-peak-unavailable") { referencePeak = null; }
                interpretation = interpretation.WithReferencePeak(referencePeak, ManagedInputBasisOrigin.EffectOutput);
            }
            else if (lut is not null)
            {
                interpretation = interpretation.WithReferencePeak(lut.WhiteNits, ManagedInputBasisOrigin.EffectOutput);
            }

            return new(encodings.Canonical, input.EncodeCurrent, input.DecodeSelected,
                new(outputEncoding, content, history, current.ContextGeneration, destinationSemantics, interpretation),
                tone, outputProgram, input.EncodeSemantics, input.DecodeSemantics, input.PreparedEncode, input.PreparedDecode, gamut,
                input.Interpretation.CurrentEncoding is { } inputEncoding && input.Interpretation.CurrentSemantics is { } inputSemantics
                    ? new(inputEncoding, inputSemantics) : null, lut)
            {
                Mapping = mapping
            };

            (ColorEncodingPlan Program, ColorEncoding Encoding, ManagedEffectProcessingSemantics Semantics) ResolveOutput()
            {
                if (item.PreserveInputEncoding)
                {
                    // 前段の CST が指定した原色と伝達関数のまま、線形化した RGB にマッピングを適用する。
                    var encoding = current.ProcessingEncoding;
                    var semantics = current.ProcessingSemantics
                        ?? throw new NotSupportedException("mapping-input-processing-semantics-unavailable");
                    return (encodings.Compile(encoding), encoding, semantics);
                }

                if (project is null || projectSemantics is null)
                {
                    throw new NotSupportedException("cst-project-processing-reference-unavailable");
                }

                var (program, semanticsForOutput) = OutputColorSettingsResolver.Resolve(plan, project, projectSemantics, encodings, projectOutput?.SdrWhiteNits);
                return (program, ColorEncoding.FromProgram(program), semanticsForOutput);
            }
        }

        private static (ManagedEffectContentState Content, MappingHistorySummary History, ManagedInputInterpretation Interpretation)
            ApplyToneMetadata(EffectColorState current, InputInterpretationPlan input, MobiusToneMappingPlan? tone,
                ColorEncodingPlan outputProgram, CstToneLutPlan? lut)
        {
            var content = input.Content;
            var interpretation = input.Interpretation;
            var history = current.MappingHistory;
            if (lut is not null)
            {
                var white = lut.WhiteNits;
                var mapping = FormattableString.Invariant($"cst-ymm4-lut/{lut.Method}/{white:R}");
                content = new(content.Fingerprint + "/" + mapping, ColorEncoding.Canonical, false,
                    checked(content.Generation + 1), new(white, white));
                return (content, new([.. history.MappingIds, mapping], history.Fingerprint + "/" + mapping),
                    interpretation.MarkModified().WithoutSourcePeak());
            }
            if (tone is not null)
            {
                interpretation = interpretation.MarkModified();
                var values = new[] { tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix };
                var mapping = (tone.Mode == 3 ? "cst-rgb-clip-v1/" : "cst-mobius-v2/") + tone.Mode + "/" + outputProgram.DescribePreparation() + "/"
                    + string.Join("/", values.Select(value => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
                content = new(content.Fingerprint + "/" + mapping, ColorEncoding.Canonical, false,
                    checked(content.Generation + 1), content.Luminance is { } luminance
                        ? new(luminance.ReferenceWhiteNits, luminance.NominalPeakNits) : null);
                history = new([.. history.MappingIds, mapping], history.Fingerprint + "/" + mapping);
            }
            return (content, history, interpretation);
        }

    }
}
