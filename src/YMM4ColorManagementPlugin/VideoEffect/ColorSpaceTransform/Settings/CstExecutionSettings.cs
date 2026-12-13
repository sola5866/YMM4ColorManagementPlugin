using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings
{
    internal readonly record struct CstExecutionSnapshot(CstManagedPlan Plan, long ToneRevision,
        bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
        CstPreparedTone? Tone, (long Host, long Project)? Project, ToneMapping AcceptedMapping);

    internal sealed class CstExecutionSettings(ColorSpaceTransformVideoEffect effect, object toneGate)
    {
        private readonly CstToneState executionTone = new();
        private CstManagedPlan? managedPlan;
        private ToneMapping acceptedMapping = ToneMapping.None;
        private CstSettingsDocument? executionSettingsSnapshot;
        internal CstSettingsDocument CaptureExecutionSettings(out long revision)
        {
            lock (toneGate)
            {
                revision = executionTone.Revision;
                return executionSettingsSnapshot ??= CstSettingsDocument.Capture(effect);
            }
        }

        // 一度発行した計画は変更しない。編集時は保存用データと計画を同時に破棄する。
        internal CstExecutionSnapshot CaptureManagedExecution()
        {
            lock (toneGate)
            {
                managedPlan ??= new(executionSettingsSnapshot ??= CstSettingsDocument.Capture(effect));
                var tone = GetCstToneState();
                var accepted = !HasCstStandardObservation() && tone.HasAccepted;
                return new(managedPlan, tone.Revision, accepted, tone.InvalidSaved, tone.PreviewRejected, tone.Error,
                    accepted ? tone.Tone : null, accepted ? tone.Project : null, accepted ? acceptedMapping : ToneMapping.None);
            }
        }

        internal void InvalidateExecutionSettings(string? property)
        {
            if (property is not null && !CstEditableProperties.Names.Contains(property))
            {
                return;
            }

            lock (toneGate)
            {
                managedPlan = null;
                executionSettingsSnapshot = null;
                executionTone.SettingsChanged(property is null || property == nameof(ColorSpaceTransformVideoEffect.ToneMapping));
            }
        }
        internal (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
            (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone, (long Host, long Project)? Project) GetCstToneState()
        {
            lock (toneGate)
            {
                return (executionTone.Revision, executionTone.HasAccepted, executionTone.InvalidSaved, executionTone.PreviewRejected, executionTone.Error, executionTone.Accepted, executionTone.Project);
            }
        }
        // Integration は観測用ロックを保持したまま改訂番号を進めることがある。
        // ここで toneGate の取得や通知を行うとロック順が逆転するため、カウンターだけを更新する。
        internal void AdvanceCstToneRevision() => Interlocked.Increment(ref executionTone.Revision);
        internal (CstSettingsDocument Settings, (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error, (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone, (long Host, long Project)? Project) Tone) CaptureExecutionState()
        {
            lock (toneGate)
            {
                var tone = GetCstToneState();
                if (!HasCstStandardObservation())
                {
                    tone = (tone.Revision, false, tone.InvalidSaved, tone.PreviewRejected, tone.Error, null, null);
                }

                return (executionSettingsSnapshot ??= CstSettingsDocument.Capture(effect), tone);
            }
        }
        internal bool TryAcceptCstTone(long revision, (long Host, long Project)? project, CstPreparedTone? tone, out bool changed, ToneMapping? mapping = null)
        {
            lock (toneGate)
            {
                changed = false;
                if (revision != executionTone.Revision)
                {
                    return false;
                }

                var previous = (executionTone.Accepted, executionTone.Project, executionTone.HasAccepted, executionTone.Error, executionTone.PreviewRejected);
                var notify = !executionTone.HasAccepted || executionTone.Error is not null || executionTone.PreviewRejected;
                executionTone.Accepted = tone;
                executionTone.Project = project;
                executionTone.HasAccepted = true;
                executionTone.Error = null;
                executionTone.PreviewRejected = false;
                if (revision != Volatile.Read(ref executionTone.Revision))
                {
                    (executionTone.Accepted, executionTone.Project, executionTone.HasAccepted, executionTone.Error, executionTone.PreviewRejected) = previous;
                    return false;
                }
                acceptedMapping = mapping ?? ToneMapping.None;
                changed = notify;
                return true;
            }
        }
        internal bool RejectCstTone(long revision, string error, bool previewRejected)
        {
            lock (toneGate)
            {
                if (revision != executionTone.Revision || executionTone.Error == error && executionTone.PreviewRejected == previewRejected)
                {
                    return false;
                }

                var previous = (executionTone.Error, executionTone.PreviewRejected);
                executionTone.Error = error;
                executionTone.PreviewRejected = previewRejected;
                if (revision != Volatile.Read(ref executionTone.Revision))
                {
                    (executionTone.Error, executionTone.PreviewRejected) = previous;
                    return false;
                }
                return true;
            }
        }
        internal void ResetCstTone()
        {
            lock (toneGate)
            {
                if (!HasCstStandardObservation())
                {
                    executionTone.Reset();
                }
            }
        }

        private int standardObservation;
        internal bool HasCstStandardObservation() => Volatile.Read(ref standardObservation) == 1;

        internal bool AdoptCstManagedObservation(long revision)
        {
            lock (toneGate)
            {
                if (standardObservation == 0 || revision != Volatile.Read(ref executionTone.Revision))
                {
                    return false;
                }

                var previous = (executionTone.Accepted, executionTone.Project, executionTone.HasAccepted, executionTone.Error, executionTone.PreviewRejected, executionTone.InvalidSaved);
                executionTone.Reset();
                Volatile.Write(ref standardObservation, 0);
                if (Volatile.Read(ref executionTone.Revision) != unchecked(revision + 1))
                {
                    (executionTone.Accepted, executionTone.Project, executionTone.HasAccepted, executionTone.Error, executionTone.PreviewRejected, executionTone.InvalidSaved) = previous;
                    Volatile.Write(ref standardObservation, 1);
                    return false;
                }
                return true;
            }
        }
        internal void ActivateStandardObservation()
        {
            lock (toneGate)
            {
                if (standardObservation != 1)
                {
                    executionTone.Reset();
                    Volatile.Write(ref standardObservation, 1);
                }
            }
            effect.PublishStandardDisplay();
        }

        internal void ClearCstManagedObservation()
        {
            ResetCstTone();
            ActivateStandardObservation();
        }
    }
}
