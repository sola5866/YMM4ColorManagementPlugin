using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using System.ComponentModel;
using Newtonsoft.Json;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    internal sealed class CstDisplayObservations(ColorSpaceTransformVideoEffect effect, object toneGate, Action<string> notifyChange)
    {
        private CstDisplayValues colorDisplay = new();
        internal CstDisplayValues Current => Volatile.Read(ref colorDisplay);
        internal void UpdateColorDisplay(CstDisplayValues value, string? notification = null)
        {
            ArgumentNullException.ThrowIfNull(value);
            var previous = Interlocked.Exchange(ref colorDisplay, value);
            NotifyColorDisplay(previous, value, notification);
        }

        internal string InputInformation => FormatInputInformation(Current.Input);

        private void NotifyColorDisplay(CstDisplayValues previous, CstDisplayValues value, string? notification)
        {
            if ((previous.Input?.Availability == "Standard") != (value.Input?.Availability == "Standard"))
            {
                notifyChange(nameof(effect.EditorAutomaticInputColor));
                notifyChange(nameof(effect.EditorOutputTarget));
            }
            if (previous != value)
            {
                notifyChange(nameof(InputInformation));
            }
            else if (notification == nameof(ToneValidationStatus))
            {
                notifyChange(nameof(ToneValidationStatus));
            }

            if (previous.SourceObservedGamut != value.SourceObservedGamut || previous.SourceObservedTransfer != value.SourceObservedTransfer
                || previous.SourceInheritedGamutName != value.SourceInheritedGamutName
                || previous.SourceInheritedTransferName != value.SourceInheritedTransferName
                || previous.DestinationObservedGamut != value.DestinationObservedGamut || previous.DestinationObservedTransfer != value.DestinationObservedTransfer
                || !Nullable.Equals(previous.EditorSourceGamma, value.EditorSourceGamma) || !Nullable.Equals(previous.EditorDestinationGamma, value.EditorDestinationGamma))
            {
                notifyChange(nameof(effect.Label));
            }
        }
        private static string FormatInputInformation(CstInputDisplay? input)
        {
            if (input?.Availability == "Standard")
            {
                return ColorSpaceTransformResources.StandardInputInformation;
            }

            if (input is null)
            {
                return ColorSpaceTransformResources.UnavailableInputInformation;
            }

            if (input.Availability != "Available")
            {
                return (input.Availability == "Mixed" ? ColorSpaceTransformResources.MixedInputInformation
                    : ColorSpaceTransformResources.UnavailableInputInformation) + input.SourceLines;
            }

            return string.Format(ColorSpaceTransformResources.InputInformationFormat,
                input.Recorded ?? ColorSpaceTransformResources.MixedSourceFacts,
                input.Applied ?? ColorSpaceTransformResources.MixedSourceFacts, input.Current, input.White, input.Peak,
                input.HlgGamma?.ToString("G6") ?? "—",
                input.Modified ? ColorSpaceTransformResources.InputModified : ColorSpaceTransformResources.InputUnmodified,
                input.MaxCll?.ToString("G6") ?? ColorSpaceTransformResources.InputPeakUnavailableValue);
        }
        internal string EditorAxis(bool source, bool transfer)
        {
            if (effect.HasCstStandardObservation())
            {
                return transfer ? "srgb" : "bt709-d65";
            }

            if (source ? !effect.UseAutomaticInputColor : !effect.UseTimelineOutput)
            {
                return source ? transfer ? effect.SourceTransferId : effect.SourceGamutId : transfer ? effect.DestinationTransferId : effect.DestinationGamutId;
            }

            var display = Current;
            return (source ? transfer ? display.SourceObservedTransfer : display.SourceObservedGamut
                : transfer ? display.DestinationObservedTransfer : display.DestinationObservedGamut) ?? "unavailable";
        }
        internal string? SourceIccProfileKey => effect.UseAutomaticInputColor ? Current.SourceIccProfileKey : null;

        internal string? TimelineAxisDisplayName(bool source, bool transfer, string id)
        {
            if (EditorAxis(source, transfer) != id)
            {
                return null;
            }

            var display = Current;
            return source ? !effect.UseAutomaticInputColor ? null : transfer ? display.SourceInheritedTransferName : display.SourceInheritedGamutName
                : !effect.UseTimelineOutput ? null : transfer ? display.TimelineTransferName : display.TimelineGamutName;
        }
        internal string DescribeSpace(bool source)
        {
            var gamut = EditorAxis(source, false);
            var transfer = EditorAxis(source, true);
            if (gamut == "icc" || gamut == "mixed")
            {
                return TimelineAxisDisplayName(source, transfer: false, gamut) ?? PresetDisplayName(gamut);
            }

            if (gamut == "unavailable" && transfer == "unavailable")
            {
                return PresetDisplayName("unavailable");
            }

            var transferName = transfer == "gamma"
                ? $"Gamma {(source ? effect.EditorSourceGamma : effect.EditorDestinationGamma).ToString("G6", System.Globalization.CultureInfo.InvariantCulture)}"
                : PresetDisplayName(transfer);
            return $"{PresetDisplayName(gamut)} / {transferName}";
        }
        internal static string PresetDisplayName(string id) => CstColorDefinitions.DisplayName(id) ?? (id switch
        {
            "icc" => "ICC",
            "unavailable" => ColorSpaceTransformResources.InheritedValueUnavailable,
            "mixed" => ColorSpaceTransformResources.MixedInheritedValue,
            _ => id
        });

        internal void PublishStandardDisplay(string? executionError = null)
        {
            var settings = effect.CaptureExecutionSettings(out _);
            var input = CstNumericPlan.StandardSrgb;
            var output = input;
            string? error = executionError;
            try
            {
                if (error is null)
                {
                    _ = CstNumericPlan.Resolve(effect, TimelineSourceUsage.Paused, out _, out error, useFixedStandardColor: true);
                }
            }
            catch (Exception failure) when (failure is ArgumentException or NotSupportedException) { error ??= failure.Message.StartsWith("cst-configuration-failure:", StringComparison.Ordinal) ? failure.Message["cst-configuration-failure:".Length..] : failure.Message; }
            var state = effect.GetCstToneState();
            var tone = settings.ToneMapping!;
            var automatic = tone.Method == "Clip" ? tone.RgbClip!.Automatic == true : tone.Method == "Mobius" && tone.Mobius!.Automatic == true;
            var sourcePeak = input.NominalPeak;
            var outputPeak = output.NominalPeak;
            var manualSource = tone.Mobius!.InputPeakNits;
            UpdateRoutedColorDisplay(new()
            {
                Input = new("Standard", "", null, null, "bt709-d65-srgb", 100, 100, null, false, null, null),
                SourceObservedGamut = "bt709-d65",
                SourceObservedTransfer = "srgb",
                DestinationObservedGamut = "bt709-d65",
                DestinationObservedTransfer = "srgb",
                TimelineGamutName = PresetDisplayName("bt709-d65"),
                TimelineTransferName = PresetDisplayName("srgb"),
                EditorSourceGamma = input.Gamma,
                EditorDestinationGamma = output.Gamma,
                EditorInputWhite = input.White,
                EditorOutputWhite = output.White,
                EditorInputLinearUnitNits = input.Unit,
                EditorOutputLinearUnitNits = output.Unit,
                EditorSceneWhiteNits = input.White,
                ShowOutputHlg = false,
                EditorToneInputPeak = automatic ? sourcePeak ?? double.NaN : manualSource ?? double.NaN,
                EditorToneOutputPeak = automatic ? outputPeak ?? double.NaN : tone.Mobius.OutputPeakNits,
                EditorClippingLuminance = automatic ? outputPeak ?? double.NaN : tone.RgbClip!.LuminanceNits,
                EditorToneKnee = automatic ? outputPeak is { } peak ? peak * .5 : double.NaN : tone.Mobius.KneeNits,
                Tone = new(error ?? state.Error, state.HasAccepted, state.InvalidSaved, state.PreviewRejected)
            }, requiresStandard: true);
        }

        internal string ToneValidationStatus
        {
            get
            {
                if (!effect.ShowToneAutomatic)
                {
                    return "";
                }

                var display = Current;
                var tone = display.Tone ?? ValidateManualDisplay();
                var error = tone.Error;
                if (error is null)
                {
                    return "";
                }

                if (error == "cst-scene-white-unavailable")
                {
                    return ColorSpaceTransformResources.SceneWhiteUnavailable;
                }

                if (error == "cst-auto-peak-unavailable")
                {
                    return ColorSpaceTransformResources.AutomaticPeakUnavailable;
                }

                var reason = error == "cst-rgb-clip-invalid-peak" ? ColorSpaceTransformResources.RgbClipInvalidPeak
                    : error == "cst-mobius-invalid-parameters" ? ColorSpaceTransformResources.ToneInvalidValues : ColorSpaceTransformResources.ToneUnrepresentable;
                return string.Format(tone.HasAccepted && !tone.InvalidSaved && !tone.PreviewRejected
                    ? ColorSpaceTransformResources.TonePreviewContinues : ColorSpaceTransformResources.ToneSettingsRejected, reason);
            }
        }
        private CstToneDisplay ValidateManualDisplay()
        {
            if (effect.AutomaticTone)
            {
                return new("cst-auto-peak-unavailable", false, false, false);
            }

            try
            {
                if (effect.RgbClipTone)
                {
                    CstManualToneValidation.ValidateRgbClip(effect.ClippingLuminanceNits);
                }
                else
                {
                    CstManualToneValidation.Validate(effect.ToneInputPeakNits, effect.ToneOutputPeakNits, effect.ToneKneeNits, effect.ToneScale, effect.ToneChannelMixPercent / 100);
                }
                return new(null, false, false, false);
            }
            catch (ArgumentException error) { return new(error.Message, false, false, false); }
        }

        internal void UpdateRoutedColorDisplay(CstDisplayValues value, bool requiresStandard, string? notification = null)
        {
            CstDisplayValues previous;
            lock (toneGate)
            {
                if (effect.HasCstStandardObservation() != requiresStandard)
                {
                    return;
                }

                previous = Interlocked.Exchange(ref colorDisplay, value);
            }
            NotifyColorDisplay(previous, value, notification);
        }
    }
}
