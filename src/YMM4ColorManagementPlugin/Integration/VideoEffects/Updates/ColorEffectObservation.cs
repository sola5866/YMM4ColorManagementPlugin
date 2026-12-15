using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    // UI への通知時まで、配置を観測した時点の入力とプロジェクト設定を保持する。
    internal sealed record VideoEffectPlacementContext(ProjectColorContext Project, long Revision,
        bool HasWorkingInput, bool IncludesFacePlacement)
    {
        internal RgbColorDescription? KnownInputColor { get; init; }
        internal bool HasMixedTimelineSettings { get; init; }
    }

    // 設定画面には確定済みの値だけを渡し、定義の解決器やフレームの所有権は中核に残す。
    internal static class ColorEffectObservation
    {
        private sealed record ProjectSnapshot(ManagedEffectProjectColorContext Context, ColorEffectProject Display);
        private static readonly ConditionalWeakTable<ProjectColorContext, ProjectSnapshot> projects = new();
        private static readonly ColorDefinitionView presets = new(SharedColorPresetCatalog.GetBuiltIn());

        internal static ColorEffectPlacement Placement(VideoEffectPlacementContext placement)
        {
            var project = Snapshot(placement.Project).Display;
            var known = placement.KnownInputColor;
            return new(project, placement.Revision, placement.HasWorkingInput, placement.IncludesFacePlacement,
                known is null ? null : Encoding(known.Encoding, Describe(known), known.Definitions),
                placement.HasMixedTimelineSettings);
        }

        internal static ColorEffectPreviewInput Preview(VideoEffectPreviewInput[] inputs)
        {
            if (inputs.Length == 1)
            {
                var input = inputs[0];
                var snapshot = Snapshot(input.Project);
                var state = input.ColorState;
                var interpretation = state.InputInterpretation.ResolveProjectBasis(snapshot.Context);
                var singleDescription = input.IccColor is { } icc
                    ? Input(interpretation, input.Definitions, iccProfile: icc.Profile)
                    : Input(interpretation, input.Definitions, state.ProcessingEncoding, state.ProcessingSemantics);
                if (input.IccColor?.Luminance.ReferenceWhiteNits is { } inputWhite)
                {
                    singleDescription = WithIccWhite(singleDescription, inputWhite);
                }
                return new(snapshot.Display, singleDescription, input.Project.InputSdrWhiteNits);
            }

            // 表情など複数の対象が同じ設定を共有するときは、適用順に依存しない形で共通値を求める。
            var ordered = inputs.OrderBy(input => input.ColorState.InputInterpretation.Sources.FirstOrDefault()?.SourceId,
                StringComparer.Ordinal).ToArray();
            var first = ordered[0];
            var merged = ManagedInputInterpretation.Merge(ordered.Select(input => input.ColorState.InputInterpretation
                .ResolveProjectBasis(Snapshot(input.Project).Context)));
            double? white = ordered.All(input => input.Project.InputSdrWhiteNits == first.Project.InputSdrWhiteNits)
                ? first.Project.InputSdrWhiteNits : null;
            var profile = first.IccColor?.Profile;
            var mixedIcc = ordered.Any(input => !Equals(input.IccColor?.Profile, profile));
            var description = Input(merged, first.Definitions, merged.CurrentEncoding,
                merged.CurrentSemantics, mixedIcc ? null : profile, mixedIcc);
            if (!mixedIcc && profile is not null && first.IccColor?.Luminance.ReferenceWhiteNits is { } firstWhite
                && ordered.All(input => input.IccColor?.Luminance.ReferenceWhiteNits == firstWhite))
            {
                description = WithIccWhite(description, firstWhite);
            }
            return new(Snapshot(first.Project).Display, description, white);
        }

        private static ColorEffectInput WithIccWhite(ColorEffectInput input, double whiteNits)
        {
            return input with
            {
                Availability = ColorEffectInputAvailability.Available,
                Current = new(null, "icc", "icc", null, null, double.NaN, whiteNits, whiteNits, null, null)
            };
        }

        private static ProjectSnapshot Snapshot(ProjectColorContext project)
            => projects.GetValue(project, static context =>
            {
                var working = context.WorkingColor;
                var output = context.OutputRgbColor ?? working;
                var value = new ManagedEffectProjectColorContext(context.Project, context.OutputGeneration,
                    output.Encoding, Describe(output), context.OutputColor.ReferenceWhiteNits)
                {
                    ProcessingGeneration = context.ProcessingGeneration,
                    HdrPeakNits = context.OutputColor.PeakLuminanceNits,
                    InputSdrWhiteNits = context.InputSdrWhiteNits,
                    TimelineHdrTargetPeakNits = context.TimelineHdrTargetPeakNits,
                    WorkingEncoding = working.Encoding,
                    WorkingSemantics = Describe(working),
                    WorkingDefinitions = working.Definitions
                };
                return new(value, Project(value, output.Definitions));
            });

        private static ManagedEffectProcessingSemantics Describe(RgbColorDescription color)
            => new(color.Semantics.ReferenceKind, color.Pixels.ReferenceWhite, color.Pixels.NominalPeak);

        internal static ColorEffectProject Project(ManagedEffectProjectColorContext value, IColorDefinitionView? outputDefinitions = null)
        {
            if (value is not { ProcessingGeneration: > 0, WorkingEncoding: not null, WorkingSemantics: not null, WorkingDefinitions: not null })
            {
                throw new ArgumentException("effect-project-context-incomplete", nameof(value));
            }

            return new(new(value.Project.HostGeneration, value.Project.LocalId), value.Generation, value.ProcessingGeneration,
                Encoding(value.Encoding, value.Semantics, outputDefinitions ?? value.WorkingDefinitions),
                Encoding(value.WorkingEncoding, value.WorkingSemantics, value.WorkingDefinitions),
                value.SdrWhiteNits, value.HdrPeakNits, value.InputSdrWhiteNits, value.TimelineHdrTargetPeakNits);
        }

        internal static ColorEffectInput Input(ManagedInputInterpretation input, IColorDefinitionView? definitions = null,
            ColorEncoding? processing = null, ManagedEffectProcessingSemantics? semantics = null,
            IccRgbProfile? iccProfile = null, bool mixedIcc = false)
        {
            var current = input.CurrentEncoding is not null && input.CurrentSemantics is not null
                ? Encoding(input.CurrentEncoding, input.CurrentSemantics, definitions) : null;
            ColorEffectEncoding? actual = null;
            if (processing is not null && semantics is not null)
            {
                actual = current is not null && processing.Equals(input.CurrentEncoding)
                    && semantics.ReferenceWhiteNits == current.ReferenceWhiteNits && semantics.NominalPeakNits == current.NominalPeakNits
                    ? current : Encoding(processing, semantics, definitions);
            }
            var availability = input.Availability switch
            {
                InputInterpretationAvailability.Available => ColorEffectInputAvailability.Available,
                InputInterpretationAvailability.Mixed => ColorEffectInputAvailability.Mixed,
                _ => ColorEffectInputAvailability.Unavailable
            };
            var origin = input.BasisOrigin switch
            {
                ManagedInputBasisOrigin.Source => ColorEffectInputOrigin.Source,
                ManagedInputBasisOrigin.Project => ColorEffectInputOrigin.Project,
                ManagedInputBasisOrigin.EffectOutput => ColorEffectInputOrigin.EffectOutput,
                _ => ColorEffectInputOrigin.Unknown
            };
            return new(availability, origin, current, actual, input.IsModified,
                Array.AsReadOnly(input.Sources.Select(Source).ToArray()), input.DeclaredMaxCllNits,
                input.ReferencePeakNits, input.EffectSdrWhiteNits, iccProfile, mixedIcc);
        }

        private static ColorEffectSource Source(ManagedInputSource source)
        {
            var video = source.VideoColor;
            return new(source.Kind, source.AppliedEncoding.Definition?.Id, source.DeclaredMaxCllNits,
                video is null ? null : $"{video.Primaries.Frame}/{video.Transfer.Frame}/{video.Matrix.Frame}/{video.Range.Frame}",
                video is null ? null : $"{video.Primaries.Codec}/{video.Transfer.Codec}/{video.Matrix.Codec}/{video.Range.Codec}",
                video?.Transfer.Provenance.ToString());
        }

        internal static ColorEffectEncoding Encoding(ColorEncoding encoding, ManagedEffectProcessingSemantics semantics,
            IColorDefinitionView? definitions = null)
        {
            var parameters = encoding.Parameters;
            ColorEffectEncoding DescribeAxes(string gamut, string transfer, double gamma, string? gamutName = null, string? transferName = null)
                => new(encoding.Definition?.Id, gamut, transfer, gamutName, transferName, gamma,
                    semantics.ReferenceWhiteNits, semantics.NominalPeakNits, parameters.HlgPeakNits, parameters.HlgSystemGamma);

            if (encoding.Definition is not { } reference)
            {
                return DescribeAxes("bt2020-d65", "linear", 1);
            }

            // 組み込みとプロジェクト・素材ごとの定義はスコープとダイジェストを照合してから表示する。
            try
            {
                var view = reference.Scope == DefinitionScope.Catalog || definitions is null ? presets
                    : definitions as ColorDefinitionView ?? BorrowedColorDefinitionSnapshot.Capture(definitions, reference);
                if (TypedColorDefinition.Read(view.Resolve(reference)) is EncodingDefinition rgb
                    && TypedColorDefinition.Read(view.Resolve(rgb.Transfer)) is TransferDefinition curve)
                {
                    var gamma = parameters.TransferParameters.GetValueOrDefault("gamma", curve.Parameters.GetValueOrDefault("gamma")?.Default ?? 2.4);
                    return DescribeAxes(rgb.Primaries.Id, rgb.Transfer.Id, gamma,
                        view.Resolve(rgb.Primaries).DisplayName, curve.Source.DisplayName);
                }
            }
            catch (Exception error) when (error is System.IO.InvalidDataException or ArgumentException or NotSupportedException
                or System.Text.Json.JsonException or KeyNotFoundException)
            {
                // 軸の名前を確定できなくても、観測済みの輝度は表示できる。
            }

            return DescribeAxes("default", "icc", 2.4);
        }
    }
}
