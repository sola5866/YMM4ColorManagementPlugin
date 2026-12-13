using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning
{
    // 同じ設定改訂で選んだ条件を、実フレームの色と輝度が確定したときに解決する。
    internal sealed class CstManagedPlan(CstSettingsDocument settings)
    {
        private CstSettingsDocument.InputDocument Input => settings.Input!;
        private CstSettingsDocument.OutputDocument Output => settings.Output!;
        private CstSettingsDocument.ToneDocument Tone => settings.ToneMapping!;
        internal bool InheritInput => Input.Mode == "Automatic";
        internal bool TimelineOutput => Output.Target == "TimelineColorSpace";
        internal bool AutomaticTone => Tone.Method switch
        {
            nameof(ColorSpaceTransformToneMappingMode.Clip) => Tone.RgbClip!.Automatic!.Value,
            nameof(ColorSpaceTransformToneMappingMode.Mobius) => Tone.Mobius!.Automatic!.Value,
            _ => false,
        };

        internal string? Lut => CstToneLutPlan.Choose(Tone.Method!);

        internal bool MapsAreSupported
            => settings.UnresolvedMappingId is null &&
            Enum.TryParse<ColorSpaceTransformToneMappingMode>(Tone.Method, out var tone) && Enum.IsDefined(tone)
            && Enum.TryParse<ColorSpaceTransformGamutMappingMode>(settings.GamutMapping!.Method, out var gamut) && Enum.IsDefined(gamut);

        internal CstScenePlacement? PlaceScene(double? inputWhite, double? placementWhite)
        {
            if (InheritInput || !CstColorDefinitions.HasRole(Input.TransferId!, CstTransferRole.Scene))
            {
                return null;
            }

            var white = Input.SceneWhiteMode == nameof(CstWhiteLuminanceMode.Automatic)
                ? CstColorDefinitions.AutomaticSceneWhite(Input.TransferId, inputWhite, placementWhite)
                : Input.SceneWhiteNits;
            if (white is not { } whiteNits || !double.IsFinite(whiteNits) || whiteNits is < 1 or > 1000)
            {
                throw new NotSupportedException("cst-scene-white-unavailable");
            }

            var basis = CstCoefficients.Shared.Value.Scenes[Input.TransferId!];
            return (whiteNits, whiteNits / basis.White, basis.Peak * whiteNits / basis.White);
        }

        internal CstInputEncoding ChooseInput(CstInputFacts facts, CstScenePlacement? scene)
        {
            var gamut = Input.GamutId!;
            var transfer = Input.TransferId!;
            var gamma = transfer == "gamma" ? Input.Gamma!.Value : 1;
            if (CstColorDefinitions.HasRole(transfer, CstTransferRole.Scene))
            {
                if (scene is not { } placement)
                {
                    throw new NotSupportedException("cst-scene-placement-unavailable");
                }

                return (gamut, transfer, gamma, true, placement.WhiteNits, placement.PeakNits, null, placement.UnitNits);
            }
            if (CstColorDefinitions.HasRole(transfer, CstTransferRole.Hlg))
            {
                var peak = Input.HlgPeakNits!.Value;
                var hlgGamma = Input.HlgSystemGammaMode == nameof(CstHlgGammaMode.Automatic)
                    ? HlgDisplayParameters.SystemGammaFromPeak(peak) : Input.HlgSystemGamma!.Value;
                return (gamut, transfer, gamma, true, 100, peak, hlgGamma, null);
            }
            if (CstColorDefinitions.HasRole(transfer, CstTransferRole.Pq))
            {
                return (gamut, transfer, gamma, false, 100, 10000, null, null);
            }

            var white = CstColorDefinitions.HasRole(transfer, CstTransferRole.Linear)
                ? Input.LinearUnitNits!.Value : InputWhite(facts) ?? throw new ArgumentException("cst-auto-peak-unavailable");
            return (gamut, transfer, gamma, false, white, white, null, null);
        }

        internal double? InputWhite(CstInputFacts facts)
        {
            if (InheritInput)
            {
                return facts.ReferenceWhiteNits;
            }

            return Input.ReferenceWhiteMode == nameof(CstWhiteLuminanceMode.Automatic)
                ? facts.EffectWhiteNits ?? facts.ProjectInputWhiteNits ?? facts.ReferenceWhiteNits
                : Input.ReferenceWhiteNits;
        }

        internal double InputPeak(CstInputFacts facts, CstScenePlacement? scene)
        {
            var transfer = InheritInput ? facts.Transfer : Input.TransferId;
            if (scene is { } placement)
            {
                return placement.PeakNits;
            }
            // PQ のマッピング基準は、絶対符号値を復号する 10000 nit の尺度と別に扱う。
            if (transfer == "pq")
            {
                return InputPqPeak(facts.SourcePeakNits);
            }

            if (!InheritInput)
            {
                if (transfer == "hlg")
                {
                    return Input.HlgPeakNits!.Value;
                }

                if (transfer == "linear")
                {
                    return Input.LinearUnitNits!.Value;
                }
            }
            if (InheritInput && transfer == "hlg")
            {
                var nominalPeak = facts.NominalPeakNits ?? throw new ArgumentException("cst-auto-peak-unavailable");
                return facts.HlgPeakNits ?? nominalPeak;
            }
            return InputWhite(facts) ?? throw new ArgumentException("cst-auto-peak-unavailable");
        }

        internal double InputPqPeak(double? sourcePeakNits)
            => InheritInput || Input.PqPeakSource == nameof(CstInputPeakSource.Metadata)
                ? sourcePeakNits ?? 1000 : Input.PqPeakNits!.Value;

        internal CstOutputEncoding ChooseOutput(double referenceWhiteNits, double? projectWhiteNits)
            => CstOutputChoice.Resolve(Output, referenceWhiteNits, projectWhiteNits);

        internal double OutputPeak(CstOutputFacts facts)
        {
            if (TimelineOutput && facts.Transfer is "pq" or "hlg")
            {
                return facts.TimelineHdrTargetPeakNits ?? facts.NominalPeakNits;
            }

            if (facts.Transfer == "pq")
            {
                return Output.PqPeakSource == nameof(CstOutputPeakSource.Project)
                    ? facts.ProjectHdrPeakNits ?? throw new ArgumentException("cst-auto-peak-unavailable")
                    : Output.PqPeakNits!.Value;
            }

            return facts.Transfer == "hlg" ? facts.NominalPeakNits : facts.ReferenceWhiteNits;
        }

        internal CstToneRequest? ManualRequest()
        {
            if (AutomaticTone)
            {
                return null;
            }

            if (Tone.Method == nameof(ColorSpaceTransformToneMappingMode.Clip))
            {
                return (null, Tone.RgbClip!.LuminanceNits!.Value, 0, 1, 100);
            }

            if (Tone.Method != nameof(ColorSpaceTransformToneMappingMode.Mobius))
            {
                return null;
            }

            var mobius = Tone.Mobius!;
            return (mobius.InputPeakNits!.Value, mobius.OutputPeakNits!.Value, mobius.KneeNits!.Value,
                mobius.ExposureScale!.Value, mobius.ChannelMixPercent!.Value);
        }

        internal CstToneRequest AutomaticRequest(Func<double> readOutputPeak, Func<double> readInputPeak)
        {
            var outputPeak = readOutputPeak();
            // 黒への先行クリップでは入力ピークが未観測でも出力を確定できる。
            return Tone.Method == nameof(ColorSpaceTransformToneMappingMode.Clip) || outputPeak == 0
                ? (null, outputPeak, 0, 1, 100)
                : (readInputPeak(), outputPeak, outputPeak * .5, 1, 0);
        }

        internal (int Mode, double StartPercent, float RelativePeak)? Gamut(CstPreparedTone? tone)
        {
            var settingsValue = settings.GamutMapping!;
            if (!Enum.TryParse<ColorSpaceTransformGamutMappingMode>(settingsValue.Method, out var mode) || !Enum.IsDefined(mode))
            {
                throw new NotSupportedException("cst-mapping-not-yet-supported");
            }

            if (mode == ColorSpaceTransformGamutMappingMode.None)
            {
                return null;
            }

            return ((int)mode, settingsValue.CompressionStartPercent!.Value, tone is { Mode: not 0 } active ? active.Output : 0);
        }

        private static T Choice<T>(string? value) where T : struct, Enum => Enum.TryParse<T>(value, out var parsed) ? parsed : throw new ArgumentException("cst-snapshot-choice");
        internal double InputWhiteNits => settings.Input!.ReferenceWhiteNits!.Value;
        internal double InputHlgPeakNits => settings.Input!.HlgPeakNits!.Value;
        internal double InputHlgSystemGamma => settings.Input!.HlgSystemGamma!.Value;
        internal double InputPqPeakNits => settings.Input!.PqPeakNits!.Value;
        internal double OutputPqPeakNits => settings.Output!.PqPeakNits!.Value;
        internal string SourceGamutId => settings.Input!.GamutId!;
        internal string SourceTransferId => settings.Input!.TransferId!;
        internal double SourceGamma => settings.Input!.Gamma!.Value;
        internal string DestinationGamutId => settings.Output!.GamutId!;
        internal string DestinationTransferId => settings.Output!.TransferId!;
        internal double DestinationGamma => settings.Output!.Gamma!.Value;
        internal double GamutCompressionStartPercent => settings.GamutMapping!.CompressionStartPercent!.Value;
        internal double ToneInputPeakNits => settings.ToneMapping!.Mobius!.InputPeakNits!.Value;
        internal double ToneOutputPeakNits => settings.ToneMapping!.Mobius!.OutputPeakNits!.Value;
        internal double ClippingLuminanceNits => settings.ToneMapping!.RgbClip!.LuminanceNits!.Value;
        internal double ToneKneeNits => settings.ToneMapping!.Mobius!.KneeNits!.Value;
        internal double ToneScale => settings.ToneMapping!.Mobius!.ExposureScale!.Value;
        internal double ToneChannelMixPercent => settings.ToneMapping!.Mobius!.ChannelMixPercent!.Value;
        internal bool MobiusAutomatic => settings.ToneMapping!.Mobius!.Automatic!.Value;
        internal bool RgbClipAutomatic => settings.ToneMapping!.RgbClip!.Automatic!.Value;
        internal double OutputWhiteNits => settings.Output!.ReferenceWhiteNits!.Value;
        internal double OutputHlgPeakNits => settings.Output!.HlgPeakNits!.Value;
        internal double OutputHlgSystemGamma => settings.Output!.HlgSystemGamma!.Value;
        internal double InputLinearUnitNits => settings.Input!.LinearUnitNits!.Value;
        internal double OutputLinearUnitNits => settings.Output!.LinearUnitNits!.Value;
        internal double SceneWhiteNits => settings.Input!.SceneWhiteNits!.Value;
        internal ColorSpaceTransformToneMappingMode ToneMapping => Choice<ColorSpaceTransformToneMappingMode>(settings.ToneMapping!.Method);
        internal ColorSpaceTransformGamutMappingMode GamutMapping => Choice<ColorSpaceTransformGamutMappingMode>(settings.GamutMapping!.Method);
        internal CstInputPeakSource InputPqPeakSource => Choice<CstInputPeakSource>(settings.Input!.PqPeakSource);
        internal CstOutputPeakSource OutputPqPeakSource => Choice<CstOutputPeakSource>(settings.Output!.PqPeakSource);
        internal CstWhiteLuminanceMode InputWhiteMode => Choice<CstWhiteLuminanceMode>(settings.Input!.ReferenceWhiteMode);
        internal CstWhiteLuminanceMode OutputWhiteMode => Choice<CstWhiteLuminanceMode>(settings.Output!.ReferenceWhiteMode);
        internal CstHlgGammaMode InputHlgGammaMode => Choice<CstHlgGammaMode>(settings.Input!.HlgSystemGammaMode);
        internal CstHlgGammaMode OutputHlgGammaMode => Choice<CstHlgGammaMode>(settings.Output!.HlgSystemGammaMode);
        internal CstWhiteLuminanceMode SceneWhiteMode => Choice<CstWhiteLuminanceMode>(settings.Input!.SceneWhiteMode);
        internal bool UseAutomaticInputColor => InheritInput;
        internal CstOutputTarget OutputTarget => TimelineOutput ? CstOutputTarget.Timeline : CstOutputTarget.Explicit;
        internal bool UseProjectPqPeak => OutputPqPeakSource == CstOutputPeakSource.Project;
        internal bool UseSourceTonePeak => InputPqPeakSource == CstInputPeakSource.Metadata;
        internal bool EnableToneMapping => ToneMapping != ColorSpaceTransformToneMappingMode.None;
        internal bool UseAutomaticToneMapping => AutomaticTone;
        internal double ToneExposure => Math.Log2(ToneScale);
        internal double ToneHighlightSaturation => 100 - ToneChannelMixPercent;
    }
}
