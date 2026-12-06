using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using System.ComponentModel;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using ToneSnapshot = (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
    (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
    (long Host, long Project)? Project);
using ToneCoefficients = (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode);

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection
{
    // 設定の書込みとトーン状態の確定は本体に任せる。処理中は同じ改訂の値を読み続ける。
    internal sealed class CstEffectModel
    {
        internal readonly record struct SettingsSnapshot(long SettingsRevision, long ToneRevision, CstSettingsDocument Settings, CstPlanningEndpoint Plan);
        internal readonly record struct ExecutionSnapshot(SettingsSnapshot Settings, ToneSnapshot Tone, bool Standard);

        private readonly CstBodyEndpoint body;
        private readonly object gate = new();
        private long cachedRevision = long.MinValue;
        private CstSettingsDocument? cached;
        private readonly SettingsSnapshot? frozen;
        private readonly ToneSnapshot? frozenTone;

        internal INotifyPropertyChanged Notifications => body.Notifications;
        internal bool PreserveInputEncoding => body.PreserveInputEncoding;
        internal void RequireCommonTransform(bool available) => body.RequireCommonTransform(available);

        internal CstEffectModel(object effect)
            => body = new CstBodyEndpoint(effect);

        private CstEffectModel(CstEffectModel live, ExecutionSnapshot snapshot, CstSettingsDocument settings)
        {
            body = live.body;
            frozen = snapshot.Settings;
            cachedRevision = snapshot.Settings.SettingsRevision;
            cached = settings;
            var tone = snapshot.Tone;
            frozenTone = snapshot.Standard ? (tone.Revision, false, tone.InvalidSaved, tone.PreviewRejected, tone.Error, null, null) : tone;
        }

        internal CstEffectModel Freeze()
        {
            if (frozen is not null)
            {
                return this;
            }

            var snapshot = body.CaptureExecution();
            return new(this, snapshot, ReadSettings(snapshot.Settings));
        }

        internal SettingsSnapshot Snapshot => frozen ?? body.CaptureExecution().Settings;
        internal ToneSnapshot Tone => frozenTone ?? body.GetCstToneState();
        internal bool StandardObservation() => body.HasCstStandardObservation();
        internal bool AdoptManagedObservation(long revision) => body.AdoptCstManagedObservation(revision);
        internal void AdvanceToneRevision() => body.AdvanceCstToneRevision();
        internal void ResetTone() => body.ResetCstTone();
        internal void RestoreStandardObservation() => body.ClearCstManagedObservation();
        internal bool AcceptTone(long revision, (long Host, long Project)? project, ToneCoefficients? tone)
            => body.AcceptCstTone(revision, project, tone);
        internal bool RejectTone(long revision, string error, bool previewRejected)
            => body.RejectCstTone(revision, error, previewRejected);

        private CstSettingsDocument Settings => frozen is null ? ReadSettings(Snapshot) : cached!;

        private CstSettingsDocument ReadSettings(SettingsSnapshot snapshot)
        {
            lock (gate)
            {
                if (cachedRevision != snapshot.SettingsRevision)
                {
                    cached = snapshot.Settings;
                    cachedRevision = snapshot.SettingsRevision;
                }
                return cached!;
            }
        }

        internal void UpdateColorDisplay(CstDisplayValues value, string? notification)
            => body.PublishDisplay(value, notification);

        private static T Choice<T>(string? value) where T : struct, Enum => Enum.TryParse<T>(value, out var parsed) ? parsed : throw new ArgumentException("cst-snapshot-choice");
        internal double InputWhiteNits => Settings.Input!.ReferenceWhiteNits!.Value;
        internal double InputHlgPeakNits => Settings.Input!.HlgPeakNits!.Value;
        internal double InputHlgSystemGamma => Settings.Input!.HlgSystemGamma!.Value;
        internal double InputPqPeakNits => Settings.Input!.PqPeakNits!.Value;
        internal double OutputPqPeakNits => Settings.Output!.PqPeakNits!.Value;
        internal string SourceGamutId => Settings.Input!.GamutId!;
        internal string SourceTransferId => Settings.Input!.TransferId!;
        internal double SourceGamma => Settings.Input!.Gamma!.Value;
        internal string DestinationGamutId => Settings.Output!.GamutId!;
        internal string DestinationTransferId => Settings.Output!.TransferId!;
        internal double DestinationGamma => Settings.Output!.Gamma!.Value;
        internal double GamutCompressionStartPercent => Settings.GamutMapping!.CompressionStartPercent!.Value;
        internal double ToneInputPeakNits => Settings.ToneMapping!.Mobius!.InputPeakNits!.Value;
        internal double ToneOutputPeakNits => Settings.ToneMapping!.Mobius!.OutputPeakNits!.Value;
        internal double ClippingLuminanceNits => Settings.ToneMapping!.RgbClip!.LuminanceNits!.Value;
        internal double ToneKneeNits => Settings.ToneMapping!.Mobius!.KneeNits!.Value;
        internal double ToneScale => Settings.ToneMapping!.Mobius!.ExposureScale!.Value;
        internal double ToneChannelMixPercent => Settings.ToneMapping!.Mobius!.ChannelMixPercent!.Value;
        internal bool MobiusAutomatic => Settings.ToneMapping!.Mobius!.Automatic!.Value;
        internal bool RgbClipAutomatic => Settings.ToneMapping!.RgbClip!.Automatic!.Value;
        internal double OutputWhiteNits => Settings.Output!.ReferenceWhiteNits!.Value;
        internal double OutputHlgPeakNits => Settings.Output!.HlgPeakNits!.Value;
        internal double OutputHlgSystemGamma => Settings.Output!.HlgSystemGamma!.Value;
        internal double InputLinearUnitNits => Settings.Input!.LinearUnitNits!.Value;
        internal double OutputLinearUnitNits => Settings.Output!.LinearUnitNits!.Value;
        internal double SceneWhiteNits => Settings.Input!.SceneWhiteNits!.Value;
        internal ColorSpaceTransformToneMappingMode ToneMapping => Choice<ColorSpaceTransformToneMappingMode>(Settings.ToneMapping!.Method);
        internal ColorSpaceTransformGamutMappingMode GamutMapping => Choice<ColorSpaceTransformGamutMappingMode>(Settings.GamutMapping!.Method);
        internal CstInputPeakSource InputPqPeakSource => Choice<CstInputPeakSource>(Settings.Input!.PqPeakSource);
        internal CstOutputPeakSource OutputPqPeakSource => Choice<CstOutputPeakSource>(Settings.Output!.PqPeakSource);
        internal CstWhiteLuminanceMode InputWhiteMode => Choice<CstWhiteLuminanceMode>(Settings.Input!.ReferenceWhiteMode);
        internal CstWhiteLuminanceMode OutputWhiteMode => Choice<CstWhiteLuminanceMode>(Settings.Output!.ReferenceWhiteMode);
        internal CstHlgGammaMode InputHlgGammaMode => Choice<CstHlgGammaMode>(Settings.Input!.HlgSystemGammaMode);
        internal CstHlgGammaMode OutputHlgGammaMode => Choice<CstHlgGammaMode>(Settings.Output!.HlgSystemGammaMode);
        internal CstWhiteLuminanceMode SceneWhiteMode => Choice<CstWhiteLuminanceMode>(Settings.Input!.SceneWhiteMode);
        internal bool UseAutomaticInputColor => Snapshot.Plan.InheritInput;
        internal CstOutputTarget OutputTarget => Snapshot.Plan.TimelineOutput ? CstOutputTarget.Timeline : CstOutputTarget.Explicit;
        internal bool UseProjectPqPeak => OutputPqPeakSource == CstOutputPeakSource.Project;
        internal bool UseSourceTonePeak => InputPqPeakSource == CstInputPeakSource.Metadata;
        internal bool EnableToneMapping => ToneMapping != ColorSpaceTransformToneMappingMode.None;
        internal bool UseAutomaticToneMapping => Snapshot.Plan.AutomaticTone;
        internal double ToneExposure => Math.Log2(ToneScale);
        internal double ToneHighlightSaturation => 100 - ToneChannelMixPercent;
    }
}
