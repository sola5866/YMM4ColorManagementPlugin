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
        private bool InheritInput => Input.Mode == "Automatic";
        private bool TimelineOutput => Output.Target == "TimelineColorSpace";
        private bool AutomaticTone => Tone.Method switch
        {
            nameof(ColorSpaceTransformToneMappingMode.Clip) => Tone.RgbClip!.Automatic!.Value,
            nameof(ColorSpaceTransformToneMappingMode.Mobius) => Tone.Mobius!.Automatic!.Value,
            _ => false,
        };

        internal object? Resolve(string operation) => operation switch
        {
            "routes" => (InheritInput, TimelineOutput, AutomaticTone, MapsAreSupported),
            "scene-placement" => (Func<double?, double?, CstScenePlacement?>)PlaceScene,
            "input-encoding" => (Func<CstInputFacts, CstScenePlacement?, CstInputEncoding>)ChooseInput,
            "input-white" => (Func<CstInputFacts, double?>)ResolveInputWhite,
            "input-peak" => (Func<CstInputFacts, CstScenePlacement?, double>)ResolveInputPeak,
            "input-pq-peak" => (Func<double?, double>)ResolvePqPeak,
            "output-encoding" => (Func<double, double?, CstOutputEncoding>)ChooseOutput,
            "output-peak" => (Func<CstOutputFacts, double>)ResolveOutputPeak,
            "manual-tone" => (Func<CstPreparedTone?>)ChooseManualTone,
            "automatic-tone" => (Func<Func<double>, Func<double>, CstPreparedTone>)ChooseAutomaticTone,
            "gamut" => (Func<CstPreparedTone?, (int Mode, double StartPercent, float RelativePeak)?>)ChooseGamut,
            "lut" => CstToneLutPlan.Choose(Tone.Method!),
            _ => null,
        };

        private bool MapsAreSupported
            => settings.UnresolvedMappingId is null &&
            Enum.TryParse<ColorSpaceTransformToneMappingMode>(Tone.Method, out var tone) && Enum.IsDefined(tone)
            && Enum.TryParse<ColorSpaceTransformGamutMappingMode>(settings.GamutMapping!.Method, out var gamut) && Enum.IsDefined(gamut);

        private CstScenePlacement? PlaceScene(double? inputWhite, double? placementWhite)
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

        private CstInputEncoding ChooseInput(CstInputFacts facts, CstScenePlacement? scene)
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
                ? Input.LinearUnitNits!.Value : ResolveInputWhite(facts) ?? throw new ArgumentException("cst-auto-peak-unavailable");
            return (gamut, transfer, gamma, false, white, white, null, null);
        }

        private double? ResolveInputWhite(CstInputFacts facts)
        {
            if (InheritInput)
            {
                return facts.ReferenceWhiteNits;
            }

            return Input.ReferenceWhiteMode == nameof(CstWhiteLuminanceMode.Automatic)
                ? facts.EffectWhiteNits ?? facts.ProjectInputWhiteNits ?? facts.ReferenceWhiteNits
                : Input.ReferenceWhiteNits;
        }

        private double ResolveInputPeak(CstInputFacts facts, CstScenePlacement? scene)
        {
            var transfer = InheritInput ? facts.Transfer : Input.TransferId;
            if (scene is { } placement)
            {
                return placement.PeakNits;
            }
            // PQ のマッピング基準は、絶対符号値を復号する 10000 nit の尺度と別に扱う。
            if (transfer == "pq")
            {
                return ResolvePqPeak(facts.SourcePeakNits);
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
            return ResolveInputWhite(facts) ?? throw new ArgumentException("cst-auto-peak-unavailable");
        }

        private double ResolvePqPeak(double? sourcePeakNits)
            => InheritInput || Input.PqPeakSource == nameof(CstInputPeakSource.Metadata)
                ? sourcePeakNits ?? 1000 : Input.PqPeakNits!.Value;

        private CstOutputEncoding ChooseOutput(double referenceWhiteNits, double? projectWhiteNits)
            => CstOutputChoice.Resolve(Output, referenceWhiteNits, projectWhiteNits);

        private double ResolveOutputPeak(CstOutputFacts facts)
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

        private CstPreparedTone? ChooseManualTone()
        {
            if (AutomaticTone)
            {
                return null;
            }

            if (Tone.Method == nameof(ColorSpaceTransformToneMappingMode.Clip))
            {
                return Coefficients(MobiusToneMappingPlan.CreateRgbClip(Tone.RgbClip!.LuminanceNits!.Value));
            }

            if (Tone.Method != nameof(ColorSpaceTransformToneMappingMode.Mobius))
            {
                return null;
            }

            var mobius = Tone.Mobius!;
            return Coefficients(MobiusToneMappingPlan.Create(mobius.InputPeakNits!.Value,
                mobius.OutputPeakNits!.Value, mobius.KneeNits!.Value, mobius.ExposureScale!.Value, mobius.ChannelMixPercent!.Value / 100));
        }

        private CstPreparedTone ChooseAutomaticTone(Func<double> readOutputPeak, Func<double> readInputPeak)
        {
            var outputPeak = readOutputPeak();
            // 黒への先行クリップでは入力ピークが未観測でも出力を確定できる。
            var result = Tone.Method == nameof(ColorSpaceTransformToneMappingMode.Clip) || outputPeak == 0
                ? MobiusToneMappingPlan.CreateRgbClip(outputPeak)
                : MobiusToneMappingPlan.Create(readInputPeak(), outputPeak, outputPeak * .5, 1, 0);
            return Coefficients(result);
        }

        private (int Mode, double StartPercent, float RelativePeak)? ChooseGamut(CstPreparedTone? tone)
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

        private static CstPreparedTone Coefficients(MobiusToneMappingPlan tone)
            => (tone.Peak, tone.Output, tone.Knee, tone.Scale, tone.Coefficient, tone.ChannelMix, tone.Mode);
    }
}
