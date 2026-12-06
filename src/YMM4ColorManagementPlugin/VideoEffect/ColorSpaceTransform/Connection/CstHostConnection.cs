using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations;
using System.Text.Json;
using System.Text.Json.Serialization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using ToneSnapshot = (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
    (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
    (long Host, long Project)? Project);

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Connection
{
    internal sealed class CstHostConnection(ColorSpaceTransformVideoEffect effect, object toneGate)
    {
        private static readonly JsonSerializerOptions hostDocumentFormat = new()
        {
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        };

        private string? hostSettings;
        private long hostSettingsRevision = -1;
        private Func<string, object?>? hostPlan;

        internal (
            Func<(long SettingsRevision, long ToneRevision, string Settings, ToneSnapshot Tone, bool Standard, Func<string, object?> Plan)> Capture,
            Action<string, string?> PublishDisplay,
            Action<bool> RequireCommonTransform) BindColorManagedCst()
            => (CaptureHostState, PublishHostDisplay, RequireCommonTransform);

        private static void RequireCommonTransform(bool available)
        {
            if (!available)
            {
                throw new NotSupportedException("cst-fp32-shared-transform-unavailable");
            }
        }

        private (long SettingsRevision, long ToneRevision, string Settings, ToneSnapshot Tone, bool Standard, Func<string, object?> Plan) CaptureHostState()
        {
            lock (toneGate)
            {
                var state = effect.CaptureManagedExecution();
                var settings = state.Settings;
                if (hostSettingsRevision != settings.SettingsRevision)
                {
                    hostSettings = JsonSerializer.Serialize(settings.Settings, hostDocumentFormat);
                    hostPlan = new CstManagedPlan(settings.Settings).Resolve;
                    hostSettingsRevision = settings.SettingsRevision;
                }
                return (settings.SettingsRevision, settings.ToneRevision, hostSettings!, state.Tone, state.Standard, hostPlan!);
            }
        }

        private void PublishHostDisplay(string display, string? notification)
            => effect.SetCstManagedDisplay(JsonSerializer.Deserialize<CstDisplayValues>(display, hostDocumentFormat)
                ?? throw new InvalidOperationException("The host returned no CST display values."), notification);
    }
}
