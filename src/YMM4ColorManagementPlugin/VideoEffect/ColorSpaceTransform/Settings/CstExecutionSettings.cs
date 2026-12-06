using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings
{
    internal sealed class CstExecutionSettings(ColorSpaceTransformVideoEffect effect, object toneGate)
    {
        private readonly CstToneState executionTone = new();
        private long settingsRevision;
        private CstSettingsDocument? executionSettingsSnapshot;
        internal CstSettingsDocument CaptureExecutionSettings(out long revision)
        {
            lock (toneGate)
            {
                revision = executionTone.Revision;
                return executionSettingsSnapshot ??= CstSettingsDocument.Capture(effect);
            }
        }

        // 本体だけが保持する設定を、型を保ったまま同梱アダプターに渡す。
        internal (long SettingsRevision, long ToneRevision, CstSettingsDocument Settings) CaptureManagedSettings()
        {
            lock (toneGate)
            {
                return (settingsRevision, executionTone.Revision, executionSettingsSnapshot ??= CstSettingsDocument.Capture(effect));
            }
        }

        internal ((long SettingsRevision, long ToneRevision, CstSettingsDocument Settings) Settings,
            (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
             (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
             (long Host, long Project)? Project) Tone, bool Standard) CaptureManagedExecution()
        {
            lock (toneGate)
            {
                var snapshot = CaptureManagedSettings();
                var tone = GetCstToneState();
                tone.Revision = snapshot.ToneRevision;
                return (snapshot, tone, HasCstStandardObservation());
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
                settingsRevision++;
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
        internal bool AcceptCstTone(long revision, (long Host, long Project)? project, (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? tone)
        {
            lock (toneGate)
            {
                if (revision != executionTone.Revision)
                {
                    return false;
                }

                var previous = (executionTone.Accepted, executionTone.Project, executionTone.HasAccepted, executionTone.Error, executionTone.PreviewRejected);
                var changed = !executionTone.HasAccepted || executionTone.Error is not null || executionTone.PreviewRejected;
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
                return changed;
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
