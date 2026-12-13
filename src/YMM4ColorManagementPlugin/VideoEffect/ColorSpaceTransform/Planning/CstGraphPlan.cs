using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning
{
    // 保存済み設定が選んだ色と輝度を、公開の色変換計画とその呼び出し条件にまとめる。
    internal readonly record struct CstGraphPlan(ColorTransformPlan Transform, ColorConversionConditions Conditions,
        double? LutWhiteNits, double? ReferencePeakNits)
    {
        internal static CstGraphPlan Resolve(CstManagedState item,
            ColorEffectContext context, TimelineSourceUsage usage, ColorEffectProject? observationProject,
            out MobiusToneMappingPlan? tone, out string? toneError, out long toneRevision)
        {
            var settings = item.Planning;
            if (!settings.MapsAreSupported)
            {
                throw new NotSupportedException("cst-mapping-not-yet-supported");
            }

            var inputInfo = context.Input.ImageInfo;
            var input = inputInfo.Color;
            var inputSpace = (input as RgbFrameColor)?.ColorSpace;
            var inputWhite = inputSpace?.Luminance.ReferenceWhiteNits ?? (input as IccRgbFrameColor)?.Luminance.ReferenceWhiteNits;
            var placementWhite = context.Conditions.SdrWhiteNits ?? context.DrawingColor.SdrWhiteNits;
            var inputPeak = inputInfo.ToneOutputPeakNits ?? inputInfo.ReferencePeakNits ?? context.InputReferencePeakNits;
            CstInputFacts facts = (inputSpace is null ? null : TransferId(inputSpace.Transfer), inputWhite,
                inputSpace is null ? inputWhite : NominalPeak(inputSpace), inputSpace?.Transfer.NominalPeakNits,
                inputPeak, context.InputSdrWhiteNits, placementWhite);
            var scene = settings.PlaceScene(inputWhite, placementWhite);
            FrameColor? interpreted = null;
            if (!settings.InheritInput)
            {
                var selected = settings.ChooseInput(facts, scene);
                interpreted = DescribeChoice(selected.Gamut, selected.Transfer, selected.Gamma,
                    selected.White, selected.Peak, selected.HlgGamma, selected.SceneUnitNits);
            }

            var target = ResolveTarget();
            var numericTarget = (target as RgbFrameColor)?.ColorSpace;
            if (!item.TryResolveTone(usage, out tone, out toneError, out toneRevision, out var mapping,
                automaticPlan: () => settings.AutomaticRequest(ReadOutputPeak, () => settings.InputPeak(facts, scene)),
                observationProject: observationProject))
            {
                item.RejectTone(toneError!, toneRevision, observationProject: observationProject);
                throw new NotSupportedException("cst-configuration-failure:" + toneError);
            }

            var transfer = settings.Lut switch
            {
                "Ymm4Hlg" => ToneMapping.Ymm4Hlg,
                "Ymm4Pq" => ToneMapping.Ymm4Pq,
                _ => mapping,
            };
            var gamut = settings.Gamut(CstToneState.Encode(tone)) switch
            {
                { Mode: 1 } => GamutMapping.RgbClip,
                { Mode: 2, StartPercent: var start } => GamutMapping.LuminancePreservingSoftCompression(start),
                _ => GamutMapping.None,
            };
            var lutWhite = settings.Lut is null ? (double?)null : placementWhite;
            var conditions = new ColorConversionConditions(placementWhite, context.Conditions.GamutPeakNits);
            double? referencePeak = lutWhite;
            if (!item.PreserveInputEncoding && referencePeak is null)
            {
                try
                {
                    referencePeak = ReadOutputPeak();
                }
                catch (ArgumentException error) when (error.Message == "cst-auto-peak-unavailable")
                {
                    // ピークが未確定でも、数値変換に必要な白と伝達関数は確定済み。
                }
            }

            return new(new(target, new(transfer, gamut), interpreted), conditions, lutWhite, referencePeak);

            FrameColor ResolveTarget()
            {
                if (item.PreserveInputEncoding)
                {
                    return interpreted ?? input ?? throw new NotSupportedException("mapping-input-processing-semantics-unavailable");
                }

                if (settings.TimelineOutput)
                {
                    return new RgbFrameColor(context.DrawingColor.Space);
                }

                var projectOutput = context.ProjectOutput;
                var selected = settings.ChooseOutput(projectOutput?.Space.Luminance.ReferenceWhiteNits ?? placementWhite,
                    projectOutput?.SdrWhiteNits);
                return DescribeChoice(selected.Gamut, selected.Transfer, selected.Gamma,
                    selected.White, selected.Peak, selected.HlgGamma, sceneUnitNits: null);
            }

            double ReadOutputPeak()
            {
                var white = numericTarget?.Luminance.ReferenceWhiteNits ?? (target as IccRgbFrameColor)?.Luminance.ReferenceWhiteNits
                    ?? placementWhite;
                var curve = numericTarget?.Transfer;
                var nominal = numericTarget is null ? white : NominalPeak(numericTarget) ?? white;
                if (item.PreserveInputEncoding)
                {
                    return curve?.Kind switch
                    {
                        TransferFunctionKind.Pq => inputPeak ?? context.TimelineHdrTargetPeakNits ?? context.ProjectOutput?.TargetPeakNits ?? 1000,
                        TransferFunctionKind.Hlg => nominal,
                        _ => white,
                    };
                }

                return settings.OutputPeak((curve is null ? "icc" : TransferId(curve), white, nominal,
                    context.ProjectOutput?.TargetPeakNits, context.TimelineHdrTargetPeakNits));
            }
        }

        private static RgbFrameColor DescribeChoice(string gamut, string transfer, double gamma,
            double white, double peak, double? hlgGamma, double? sceneUnitNits)
        {
            if (!CstColorDefinitions.IsAllowed(gamut, transfer, input: true))
            {
                throw new NotSupportedException($"cst-encoding-unsupported:{gamut}/{transfer}");
            }

            var primaries = CstCoefficients.Shared.Value.Gamuts[gamut].Space;
            var curve = transfer switch
            {
                "linear" => TransferFunction.Linear,
                "srgb" => TransferFunction.Srgb,
                "bt709" => TransferFunction.Bt709,
                "gamma-2.2" => TransferFunction.Gamma(2.2),
                "gamma-2.4" => TransferFunction.Gamma(2.4),
                "gamma" => TransferFunction.Gamma(gamma),
                "pq" => TransferFunction.Pq,
                "hlg" => primaries == new RgbGamut(RgbPrimaries.Bt2020, WhitePoint.D65)
                    ? TransferFunction.Hlg(peak, hlgGamma!.Value)
                    : TransferFunction.HlgForRgbGamut(peak, hlgGamma!.Value),
                "bt709-scene" => TransferFunction.Bt709Scene,
                "hlg-scene" => TransferFunction.HlgScene,
                "sony-s-log3" => TransferFunction.SonySLog3,
                "fujifilm-f-log2" => TransferFunction.FujifilmFLog2,
                "apple-log" => TransferFunction.AppleLog,
                "nikon-n-log" => TransferFunction.NikonNLog,
                "panasonic-v-log" => TransferFunction.PanasonicVLog,
                "canon-log-3" => TransferFunction.CanonLog3,
                _ => throw new NotSupportedException($"cst-public-color-unsupported:{gamut}/{transfer}"),
            };
            var unit = transfer switch
            {
                "pq" => 10000,
                "hlg" => peak,
                _ => sceneUnitNits ?? white,
            };
            return new(ColorSpace.Rgb(primaries, curve, LuminanceDefinition.Absolute(white, unit)));
        }

        // 自動ピークの解決では PQ と HLG だけを区別する。
        private static string TransferId(TransferFunction transfer) => transfer.Kind switch
        {
            TransferFunctionKind.Pq => "pq",
            TransferFunctionKind.Hlg => "hlg",
            _ => "other",
        };

        private static double? NominalPeak(ColorSpace space)
            => space.Transfer.NominalPeakNits ?? (space.Transfer.Kind == TransferFunctionKind.Pq
                ? 10000 : space.Luminance.ReferenceWhiteNits);
    }
}
