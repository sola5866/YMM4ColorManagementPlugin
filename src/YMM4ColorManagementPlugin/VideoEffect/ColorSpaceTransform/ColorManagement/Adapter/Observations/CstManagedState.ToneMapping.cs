using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    // トーン計画の受理・検証とピーク輝度の解決を扱う。ロックと改訂番号はエフェクトが管理する。
    internal sealed partial class CstManagedState
    {
        internal bool AutomaticTone => EnableToneMapping && UseAutomaticToneMapping;
        internal bool RgbClipTone => ToneMapping == ColorSpaceTransformToneMappingMode.Clip;
        internal double ResolveClipOutputPeak(ManagedEffectProjectColorContext? project)
        {
            if (!AutomaticTone)
            {
                return ClippingLuminanceNits;
            }

            if (PreserveInputEncoding)
            {
                return ResolveObservedMappingPeak(project);
            }

            var context = project ?? throw new ArgumentException("cst-auto-peak-unavailable");
            var output = ColorSettings.OutputColorSettingsResolver.ResolveForEditor(this, context);
            var definitions = Planning.TimelineOutput ? context.WorkingDefinitions! : ColorSettings.ColorEncodingResolver.BuiltInView;
            var transfer = new ColorSettings.ColorEncodingResolver(definitions, null).Basis(ColorEncoding.FromProgram(output.Program), output.Semantics, false).TransferId;
            return ResolveAutomaticOutputPeak(transfer, output.Semantics, context);
        }
        private double AutomaticValue(int index, double manual)
        {
            if (!AutomaticTone)
            {
                return manual;
            }

            if (RgbClipTone)
            {
                try
                {
                    return index == 1 ? ResolveClipOutputPeak(EditorOutputContext) : manual;
                }
                catch (ArgumentException) { return double.NaN; }
            }
            try
            {
                var peaks = ResolveAutomaticPeaks();
                return index == 0 ? peaks.Input : index == 1 ? peaks.Output : peaks.Output * .5;
            }
            catch (ArgumentException) { return double.NaN; }
            catch (NotSupportedException error) when (error.Message == "cst-scene-white-unavailable") { return double.NaN; }
        }

        internal bool TryResolveTone(TimelineSourceUsage usage, out MobiusToneMappingPlan? tone, out string? error, out long revision, ManagedInputInterpretation? input = null,
            Func<MobiusToneMappingPlan?>? automaticPlan = null, ManagedEffectProjectColorContext? observationProject = null)
        {
            lock (toneGate)
            {
                revision = toneRevision;
                error = null;
                tone = null;
                if (!ShowToneAutomatic)
                {
                    return true;
                }

                try
                {
                    tone = AutomaticTone && automaticPlan is not null ? automaticPlan() : ReadTone(input);
                    return true;
                }
                catch (ArgumentException failure) { error = failure.Message; }
                // 自動設定に必要なピークが不明なら、プレビューではトーン変換を省いて継続する。
                // 書き出しでは出力色と配置に使う設定が確定していることを要求する。
                if (error == "cst-auto-peak-unavailable")
                {
                    return usage != TimelineSourceUsage.Exporting;
                }

                if (usage == TimelineSourceUsage.Exporting || invalidSavedTone || !hasAcceptedTone || observationProject is not null && acceptedToneProject != observationProject.Project)
                {
                    return false;
                }

                tone = acceptedTone;
                return true;
            }
        }

        private MobiusToneMappingPlan ReadTone(ManagedInputInterpretation? input = null)
        {
            var plan = Planning;
            if (!plan.AutomaticTone)
            {
                return plan.ManualTone() ?? throw new InvalidOperationException("cst-manual-tone-unavailable");
            }

            return plan.AutomaticToneFor(ReadOutputPeak,
                () => ResolveAutomaticInputPeak(input ?? ObservedInput, projectInputWhiteNits: ObservedProjectInputWhite));

            double ReadOutputPeak() => RgbClipTone ? ResolveClipOutputPeak(EditorOutputContext) : ResolveEditorOutputPeak();
        }

        internal bool TryGetAcceptedTone(TimelineSourceUsage usage, out MobiusToneMappingPlan? tone, ManagedEffectProjectColorContext? observationProject = null)
        {
            lock (toneGate)
            {
                tone = acceptedTone;
                return usage != TimelineSourceUsage.Exporting && !invalidSavedTone && hasAcceptedTone && (observationProject is null || acceptedToneProject == observationProject.Project);
            }
        }

        internal void AcceptTone(MobiusToneMappingPlan? tone, long revision, ManagedEffectProjectColorContext? observationProject = null)
        {
            var owner = liveOwner ?? this;
            bool changed;
            lock (owner.projectContextGate)
            {
                if (observationProject is not null && !owner.CanObserveUpdate(observationProject))
                {
                    return;
                }
            }
            changed = model.AcceptTone(revision, observationProject?.Project is { } p ? (p.HostGeneration, p.LocalId) : null,
                tone is null ? null : (tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, tone.Mode));
            if (changed)
            {
                owner.PublishDisplay("ToneValidationStatus");
            }
        }
        internal void RejectTone(string error, long revision, bool previewRejected = false, ManagedEffectProjectColorContext? observationProject = null)
        {
            var owner = liveOwner ?? this;
            bool changed;
            lock (owner.projectContextGate)
            {
                if (observationProject is not null && !owner.CanObserveUpdate(observationProject))
                {
                    return;
                }
            }
            changed = model.RejectTone(revision, error, previewRejected);
            if (changed)
            {
                owner.PublishDisplay("ToneValidationStatus");
            }
        }

        internal double ResolveAutomaticOutputPeak(string transfer, ManagedEffectProcessingSemantics semantics, ManagedEffectProjectColorContext? project)
            => Planning.OutputPeak((transfer, semantics.ReferenceWhiteNits, semantics.NominalPeakNits, project?.HdrPeakNits, project?.TimelineHdrTargetPeakNits));

        internal double MappingOutputPeak(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics,
            ManagedInputInterpretation input, ManagedEffectProjectColorContext? project, IColorDefinitionView? definitions)
            => DescribeEncoding(encoding, definitions).Transfer switch
            {
                "pq" => input.ReferencePeakNits ?? project?.TimelineHdrTargetPeakNits ?? project?.HdrPeakNits ?? 1000,
                "hlg" => semantics.NominalPeakNits,
                _ => semantics.ReferenceWhiteNits,
            };

        private double ResolveObservedMappingPeak(ManagedEffectProjectColorContext? project)
        {
            var input = ObservedInput;
            var encoding = Volatile.Read(ref observation).ProcessingEncoding ?? input.CurrentEncoding;
            var semantics = Volatile.Read(ref observedProcessingSemantics) ?? input.CurrentSemantics;
            if (encoding is null || semantics is null)
            {
                throw new ArgumentException("cst-auto-peak-unavailable");
            }

            return MappingOutputPeak(encoding, semantics, input, project, ObservedInputDefinitions);
        }

        private ManagedEffectProjectColorContext? EditorOutputContext => UseTimelineOutput ? TimelineOutputContext : ObservedProjectContext;
        private double ResolveEditorOutputPeak()
        {
            if (PreserveInputEncoding)
            {
                return ResolveObservedMappingPeak(EditorOutputContext);
            }

            var context = EditorOutputContext ?? throw new ArgumentException("cst-auto-peak-unavailable");
            var output = ColorSettings.OutputColorSettingsResolver.ResolveForEditor(this, context);
            var transfer = DescribeEncoding(ColorEncoding.FromProgram(output.Program)).Transfer;
            return ResolveAutomaticOutputPeak(transfer, output.Semantics, context);
        }

        private (double Input, double Output) ResolveAutomaticPeaks()
        {
            var outputPeak = ResolveEditorOutputPeak();
            double inputPeak;
            try
            {
                inputPeak = ResolveAutomaticInputPeak(ObservedInput, projectInputWhiteNits: ObservedProjectInputWhite);
            }
            catch (ArgumentException) when (outputPeak == 0) { inputPeak = double.NaN; }
            return (inputPeak, outputPeak);
        }
    }
}
