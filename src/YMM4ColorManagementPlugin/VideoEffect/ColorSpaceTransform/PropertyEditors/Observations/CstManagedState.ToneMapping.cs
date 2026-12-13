using PublicTone = YMM4ColorManagementPlugin.PluginApi.ToneMapping;
using System.ComponentModel;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    // トーン計画の受理・検証とピーク輝度の解決を扱う。ロックと改訂番号はエフェクトが管理する。
    internal sealed partial class CstManagedState
    {
        internal bool AutomaticTone => EnableToneMapping && UseAutomaticToneMapping;
        internal bool RgbClipTone => ToneMapping == ColorSpaceTransformToneMappingMode.Clip;
        internal double ResolveClipOutputPeak(ColorEffectProject? project)
        {
            if (!AutomaticTone)
            {
                return ClippingLuminanceNits;
            }

            if (PreserveInputEncoding)
            {
                return ResolveObservedMappingPeak(project);
            }

            return ResolveEditorOutputPeak();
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

        internal bool TryResolveTone(TimelineSourceUsage usage, out MobiusToneMappingPlan? tone, out string? error,
            out long revision, ColorEffectInput? input = null)
            => TryResolveTone(usage, out tone, out error, out revision, out _, input);

        internal bool TryResolveTone(TimelineSourceUsage usage, out MobiusToneMappingPlan? tone, out string? error,
            out long revision, out PublicTone mapping, ColorEffectInput? input = null,
            Func<CstToneRequest>? automaticPlan = null, ColorEffectProject? observationProject = null)
        {
            lock (toneGate)
            {
                revision = toneRevision;
                error = null;
                tone = null;
                mapping = PublicTone.None;
                if (!ShowToneAutomatic)
                {
                    return true;
                }

                try
                {
                    var request = AutomaticTone && automaticPlan is not null ? automaticPlan() : ReadTone(input);
                    if (TryPrepareTone(request, out tone, out mapping, out error))
                    {
                        return true;
                    }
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
                mapping = Snapshot.AcceptedMapping;
                return true;
            }
        }

        private static bool TryPrepareTone(CstToneRequest request, out MobiusToneMappingPlan? tone,
            out PublicTone mapping, out string? error)
        {
            // プレビューの受理記録には係数を、公開グラフには丸める前の要求値を渡す。
            var result = request.InputNits is { } input
                ? PublicTone.TryMobius(input, request.OutputNits, request.KneeNits, Math.Log2(request.Scale), 100 - request.MixPercent)
                : PublicTone.TryRgbClip(request.OutputNits);
            if (!result.TryGet(out var value))
            {
                mapping = PublicTone.None;
                tone = null;
                error = result.Detail;
                return false;
            }

            mapping = value;
            return value.Kind == ToneMappingKind.RgbClip
                ? MobiusToneMappingPlan.TryCreateRgbClip(value.OutputPeakNits!.Value, out tone, out error)
                : MobiusToneMappingPlan.TryCreate(value.InputPeakNits!.Value, value.OutputPeakNits!.Value, value.KneeNits!.Value,
                    Math.Pow(2, value.ExposureEv!.Value), (100 - value.HighlightSaturationPercent!.Value) / 100, out tone, out error);
        }

        private CstToneRequest ReadTone(ColorEffectInput? input = null)
        {
            var plan = Planning;
            if (!plan.AutomaticTone)
            {
                return plan.ManualRequest() ?? throw new InvalidOperationException("cst-manual-tone-unavailable");
            }

            return plan.AutomaticRequest(ReadOutputPeak,
                () => ResolveAutomaticInputPeak(input ?? ObservedInput, projectInputWhiteNits: ObservedProjectInputWhite));

            double ReadOutputPeak() => RgbClipTone ? ResolveClipOutputPeak(EditorOutputContext) : ResolveEditorOutputPeak();
        }

        internal bool TryGetAcceptedTone(TimelineSourceUsage usage, out MobiusToneMappingPlan? tone, ColorEffectProject? observationProject = null)
        {
            lock (toneGate)
            {
                tone = acceptedTone;
                return usage != TimelineSourceUsage.Exporting && !invalidSavedTone && hasAcceptedTone && (observationProject is null || acceptedToneProject == observationProject.Project);
            }
        }

        internal void AcceptTone(MobiusToneMappingPlan? tone, long revision, ColorEffectProject? observationProject = null,
            PublicTone? mapping = null)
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
            changed = effect.AcceptManagedTone(revision, observationProject?.Project is { } p ? (p.HostGeneration, p.LocalId) : null,
                tone is null ? null : (tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, tone.Mode),
                mapping ?? PublicTone.None);
            if (changed)
            {
                owner.PublishDisplay("ToneValidationStatus");
            }
        }
        internal void RejectTone(string error, long revision, bool previewRejected = false, ColorEffectProject? observationProject = null)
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
            changed = effect.RejectCstTone(revision, error, previewRejected);
            if (changed)
            {
                owner.PublishDisplay("ToneValidationStatus");
            }
        }

        private double ResolveObservedMappingPeak(ColorEffectProject? project)
        {
            var input = ObservedInput;
            var encoding = input.Processing ?? input.Current ?? throw new ArgumentException("cst-auto-peak-unavailable");
            return encoding.TransferId switch
            {
                "pq" => input.ReferencePeakNits ?? project?.TimelineHdrTargetPeakNits ?? project?.HdrPeakNits ?? 1000,
                "hlg" => encoding.NominalPeakNits,
                _ => encoding.ReferenceWhiteNits,
            };
        }

        private ColorEffectProject? EditorOutputContext => UseTimelineOutput ? TimelineOutputContext : ObservedProjectContext;
        private double ResolveEditorOutputPeak()
        {
            if (PreserveInputEncoding)
            {
                return ResolveObservedMappingPeak(EditorOutputContext);
            }

            var context = EditorOutputContext ?? throw new ArgumentException("cst-auto-peak-unavailable");
            var plan = Planning;
            if (plan.TimelineOutput)
            {
                var working = context.Working;
                return plan.OutputPeak((working.TransferId, working.ReferenceWhiteNits, working.NominalPeakNits,
                    context.HdrPeakNits, context.TimelineHdrTargetPeakNits));
            }

            var output = plan.ChooseOutput(context.Output.ReferenceWhiteNits, context.SdrWhiteNits);
            return plan.OutputPeak((output.Transfer, output.White, output.Peak, context.HdrPeakNits, context.TimelineHdrTargetPeakNits));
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
