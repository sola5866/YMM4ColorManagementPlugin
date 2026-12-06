// カラーマネジメント側が表示を担当している間に観測値を公開し、公開中に届いた変更は次の反映にまとめる。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations;
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState
    {
        private static readonly IReadOnlySet<string> EditableNames = CstEditableProperties.Names;
        internal void AdoptManagedObservation()
        {
            if (model.AdoptManagedObservation(model.Snapshot.ToneRevision))
            {
                PublishDisplay();
            }
        }
        internal void RestoreStandardObservation() => model.RestoreStandardObservation();
        private void PublishDisplay(string? notification = null)
        {
            if (model.StandardObservation())
            {
                return;
            }

            lock (displayGate)
            {
                displayDirty = true;
                if (notification == "ToneValidationStatus")
                {
                    pendingToneNotification = true;
                }

                if (publishing)
                {
                    return;
                }

                publishing = true;
            }
            try
            {
                while (true)
                {
                    bool forceTone;
                    lock (displayGate)
                    {
                        displayDirty = false;
                        forceTone = pendingToneNotification;
                        pendingToneNotification = false;
                    }
                    model.UpdateColorDisplay(new CstDisplayValues()
                    {
                        EditorInputPqPeak = EditorInputPqPeak,
                        EditorOutputPqPeak = EditorOutputPqPeak,
                        EditorSourceGamma = EditorSourceGamma,
                        EditorDestinationGamma = EditorDestinationGamma,
                        EditorInputWhite = EditorInputWhite,
                        EditorHlgPeak = EditorHlgPeak,
                        EditorHlgGamma = EditorHlgGamma,
                        Input = CaptureInputDisplay(),
                        EditorToneInputPeak = EditorToneInputPeak,
                        EditorToneOutputPeak = EditorToneOutputPeak,
                        EditorClippingLuminance = EditorClippingLuminance,
                        EditorToneKnee = EditorToneKnee,
                        Tone = CaptureToneDisplay(),
                        ShowOutputHlg = ShowOutputHlg,
                        EditorOutputWhite = EditorOutputWhite,
                        EditorOutputHlgPeak = EditorOutputHlgPeak,
                        EditorOutputHlgGamma = EditorOutputHlgGamma,
                        EditorInputLinearUnitNits = EditorInputLinearUnitNits,
                        EditorOutputLinearUnitNits = EditorOutputLinearUnitNits,
                        EditorSceneWhiteNits = EditorSceneWhiteNits,
                        SourceObservedGamut = EditorAxis(true, false),
                        SourceObservedTransfer = EditorAxis(true, true),
                        SourceIccProfileKey = UseAutomaticInputColor ? Volatile.Read(ref observation).IccProfile?.ContentFingerprint : null,
                        SourceInheritedGamutName = TimelineAxisDisplayName(true, false, EditorAxis(true, false)),
                        SourceInheritedTransferName = TimelineAxisDisplayName(true, true, EditorAxis(true, true)),
                        DestinationObservedGamut = EditorAxis(false, false),
                        DestinationObservedTransfer = EditorAxis(false, true),
                        TimelineGamutName = TimelineAxisDisplayName(false, false, EditorAxis(false, false)),
                        TimelineTransferName = TimelineAxisDisplayName(false, true, EditorAxis(false, true)),
                    }, forceTone ? "ToneValidationStatus" : null);
                    lock (displayGate)
                    {
                        if (displayDirty)
                        {
                            continue;
                        }

                        publishing = false;
                        return;
                    }
                }
            }
            catch
            {
                lock (displayGate)
                {
                    publishing = false;
                }

                throw;
            }
        }
    }
}
