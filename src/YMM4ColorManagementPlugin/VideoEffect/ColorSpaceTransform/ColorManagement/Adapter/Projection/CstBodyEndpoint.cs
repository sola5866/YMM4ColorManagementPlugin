using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
using System.ComponentModel;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform;
using System.Text.Json;
using System.Text.Json.Serialization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using ToneSnapshot = (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
    (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
    (long Host, long Project)? Project);
using ToneCoefficients = (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode);
using CaptureCst = System.Func<(long SettingsRevision, long ToneRevision, string Settings,
    (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
        (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
        (long Host, long Project)? Project) Tone, bool Standard,
    System.Func<string, object?> Plan)>;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection
{
    // 設定と観測の所有者は CST 本体。呼出先は配置ごとに一度だけ束縛する。
    internal sealed class CstBodyEndpoint
    {
        private static readonly JsonSerializerOptions hostDocumentFormat = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private readonly CaptureCst capture;
        private readonly Action<string, string?> publishDisplay;
        private readonly object gate = new();
        private string? settingsJson;
        private CstSettingsDocument? settings;
        private CstPlanningEndpoint? plan;

        internal CstBodyEndpoint(object body)
        {
            if (body is not ColorSpaceTransformVideoEffect effect)
            {
                throw new NotSupportedException("cst-body-identity");
            }

            PreserveInputEncoding = effect.PreserveInputEncoding;
            Notifications = effect;
            (capture, publishDisplay, RequireCommonTransform) = effect.BindColorManagedCst();
            GetCstToneState = effect.GetCstToneState;
            HasCstStandardObservation = effect.HasCstStandardObservation;
            AdoptCstManagedObservation = effect.AdoptCstManagedObservation;
            AdvanceCstToneRevision = effect.AdvanceCstToneRevision;
            ResetCstTone = effect.ResetCstTone;
            ClearCstManagedObservation = effect.ClearCstManagedObservation;
            AcceptCstTone = effect.AcceptCstTone;
            RejectCstTone = effect.RejectCstTone;
        }

        internal bool PreserveInputEncoding { get; }
        internal Action<bool> RequireCommonTransform
        {
            get;
        }
        internal INotifyPropertyChanged Notifications
        {
            get;
        }
        internal void PublishDisplay(CstDisplayValues display, string? notification)
            => publishDisplay(JsonSerializer.Serialize(display, hostDocumentFormat), notification);
        internal Func<ToneSnapshot> GetCstToneState
        {
            get;
        }
        internal Func<bool> HasCstStandardObservation
        {
            get;
        }
        internal Func<long, bool> AdoptCstManagedObservation
        {
            get;
        }
        internal Action AdvanceCstToneRevision
        {
            get;
        }
        internal Action ResetCstTone
        {
            get;
        }
        internal Action ClearCstManagedObservation
        {
            get;
        }
        internal Func<long, (long Host, long Project)?, ToneCoefficients?, bool> AcceptCstTone
        {
            get;
        }
        internal Func<long, string, bool, bool> RejectCstTone
        {
            get;
        }

        internal CstEffectModel.ExecutionSnapshot CaptureExecution()
        {
            var value = capture();
            lock (gate)
            {
                if (!ReferenceEquals(settingsJson, value.Settings))
                {
                    settings = JsonSerializer.Deserialize<CstSettingsDocument>(value.Settings, hostDocumentFormat)
                        ?? throw new InvalidOperationException("The CST settings snapshot is empty.");
                    plan = new CstPlanningEndpoint(value.Plan);
                    settingsJson = value.Settings;
                }
                return new(new(value.SettingsRevision, value.ToneRevision, settings!, plan!), value.Tone, value.Standard);
            }
        }

    }
}
