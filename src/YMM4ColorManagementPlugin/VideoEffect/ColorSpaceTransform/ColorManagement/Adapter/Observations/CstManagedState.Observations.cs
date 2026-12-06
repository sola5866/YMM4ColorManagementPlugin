using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.ComponentModel;
using YMM4ColorManagementPlugin.ColorModel.Definitions;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    // 実際の入力とプロジェクトを観測し、編集画面に渡す値を組み立てる。設定の所有者はエフェクト本体。
    internal sealed partial class CstManagedState
    {
        internal ManagedEffectProjectColorContext? ObservedProjectContext => Volatile.Read(ref projectContext);
        private ManagedEffectProjectColorContext? TimelineOutputContext
            => Volatile.Read(ref mixedTimelineSettings) ? null : ObservedProjectContext;
        internal bool ObserveProject(ManagedEffectProjectColorContext context, bool isNotification = true,
            long? placementRevision = null, bool hasWorkingInput = false, bool isFace = false,
            RgbColorDescription? knownInput = null, bool mixedTimeline = false)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.ProcessingGeneration <= 0 || context.WorkingEncoding is null || context.WorkingSemantics is null || context.WorkingDefinitions is null)
            {
                throw new ArgumentException("cst-project-context-incomplete", nameof(context));
            }

            bool changedOwner;
            lock (projectContextGate)
            {
                if (!isNotification && !CanObserveUpdate(context))
                {
                    return false;
                }
                if (!isNotification && mixedTimelineSettings)
                {
                    // 描画の設定は実際の配置から得る。編集欄は複数の配置を示す通知を維持する。
                    return true;
                }

                if (context.Project.HostGeneration < newestHostGeneration)
                {
                    return false;
                }

                if (isNotification)
                {
                    projectNotificationReceived = true;
                }

                newestHostGeneration = context.Project.HostGeneration;
                var previous = projectContext;
                changedOwner = previous is not null && previous.Project != context.Project;
                if (previous is not null && previous.Project == context.Project && previous.Generation > context.Generation)
                {
                    return false;
                }

                if (previous is not null && previous.Project == context.Project)
                {
                    if (previous.ProcessingGeneration > context.ProcessingGeneration)
                    {
                        return false;
                    }
                }
                var changedPlacement = placementRevision.HasValue && (this.placementRevision != placementRevision
                    || this.hasWorkingInput != hasWorkingInput || this.isFace != isFace
                    || !ReferenceEquals(knownInputColor, knownInput) || mixedTimelineSettings != mixedTimeline);
                if (!changedPlacement && previous is not null && previous.Project == context.Project && previous.Generation == context.Generation
                    && previous.Encoding.Equals(context.Encoding) && SameSemantics(previous.Semantics, context.Semantics)
                    && previous.InputSdrWhiteNits == context.InputSdrWhiteNits && previous.SdrWhiteNits == context.SdrWhiteNits && previous.HdrPeakNits == context.HdrPeakNits
                    && previous.TimelineHdrTargetPeakNits == context.TimelineHdrTargetPeakNits
                    && previous.ProcessingGeneration == context.ProcessingGeneration && Equals(previous.WorkingEncoding, context.WorkingEncoding) && SameSemantics(previous.WorkingSemantics, context.WorkingSemantics))
                {
                    return true;
                }
                // 本体側のこの入口は、確定済み計画の改訂番号を原子的に進めるだけ。
                // 本体の設定ロックは取得せず、コールバックも発行しない。
                model.AdvanceToneRevision();
                Volatile.Write(ref projectContext, context);
                if (placementRevision is { } revision)
                {
                    this.placementRevision = revision;
                    this.hasWorkingInput = hasWorkingInput;
                    this.isFace = isFace;
                    knownInputColor = knownInput;
                    Volatile.Write(ref mixedTimelineSettings, mixedTimeline);
                }
                if (changedPlacement || changedOwner
                    || isNotification && placementRevision.HasValue && previous?.ProcessingGeneration != context.ProcessingGeneration)
                {
                    ClearInputObservation();
                }
            }
            if (changedOwner)
            {
                model.ResetTone();
            }

            OnPropertyChanged("InputInformation");
            OnPropertyChanged("Label");
            return true;
        }
        // 編集画面で有効な観測は通知に従って更新する。すでに受理された CPU 描画の条件は別に保持する。
        // projectContextGate の保持中にだけ呼び出す。
        private bool CanObserveUpdate(ManagedEffectProjectColorContext? context)
            => !projectNotificationReceived || context is not null && projectContext is { } current
                && context.Project == current.Project && context.Generation >= current.Generation
                && context.ProcessingGeneration >= current.ProcessingGeneration;
        private void ClearInputObservation()
        {
            observation = new(ManagedInputInterpretation.Unavailable, null, null, null);
            observedProcessingSemantics = null;
            observedProjectProcessingSemantics = null;
            hasPreviewObservation = false;
            latestPreviewFrame = null;
        }

        internal bool ObserveUpdate(ManagedEffectProjectColorContext? context, ManagedInputInterpretation input,
            double? projectWhite, ColorEncoding? projectEncoding, ColorEncoding? processingEncoding,
            ManagedEffectProcessingSemantics? processing, ManagedEffectProcessingSemantics? projectProcessing,
            long renderPlacementRevision = long.MaxValue, FrameStamp? frame = null, IColorDefinitionView? definitions = null,
            IccRgbProfile? iccProfile = null, bool mixedIcc = false)
        {
            lock (projectContextGate)
            {
                if (!CanObserveUpdate(context) || renderPlacementRevision < placementRevision || !IsCurrentPreviewFrame(frame))
                {
                    return false;
                }
            }

            var revision = model.Snapshot.ToneRevision;
            if (context is not null && !ObserveProject(context, isNotification: false))
            {
                return false;
            }

            bool changed;
            lock (projectContextGate)
            {
                if (!CanObserveUpdate(context) || renderPlacementRevision < placementRevision || !IsCurrentPreviewFrame(frame))
                {
                    return false;
                }

                var previous = observation;
                changed = !hasPreviewObservation || !SameInputInformation(previous.Input, input) || previous.ProjectWhite != projectWhite
                    || !Equals(previous.IccProfile, iccProfile) || previous.MixedIcc != mixedIcc
                    || !Equals(previous.ProjectEncoding, projectEncoding) || !Equals(previous.ProcessingEncoding, processingEncoding)
                    || !SameSemantics(observedProcessingSemantics, processing) || !SameSemantics(observedProjectProcessingSemantics, projectProcessing);
                observation = new(input, projectWhite, projectEncoding, processingEncoding, definitions, iccProfile, mixedIcc);
                observedProcessingSemantics = processing;
                observedProjectProcessingSemantics = projectProcessing;
                hasPreviewObservation = true;
                latestPreviewFrame = frame;
            }
            var adopted = model.AdoptManagedObservation(revision);
            if (changed || adopted)
            {
                PublishDisplay();
            }

            return true;
        }
        private bool IsCurrentPreviewFrame(FrameStamp? frame) => frame is null
            || frame.Value.Domain == ExecutionDomain.Preview && (latestPreviewFrame is not { } last
                || frame.Value.Root.HostGeneration > last.Root.HostGeneration
                || frame.Value.Root.HostGeneration == last.Root.HostGeneration && frame.Value.UpdateSequence >= last.UpdateSequence);

        internal void ClearAbsentFaceInput(long renderPlacementRevision, FrameStamp frame)
        {
            lock (projectContextGate)
            {
                if (!isFace || renderPlacementRevision < placementRevision || latestPreviewFrame?.Root != frame.Root
                    || !IsCurrentPreviewFrame(frame))
                {
                    return;
                }

                ClearInputObservation();
                latestPreviewFrame = frame;
            }
            PublishDisplay();
        }
        internal ManagedInputInterpretation ObservedInput
        {
            get
            {
                lock (projectContextGate)
                {
                    if (!hasPreviewObservation && knownInputColor is { } known)
                    {
                        return ManagedInputInterpretation.Unavailable
                            .WithProcessingBasis(known.Encoding, ColorSpaceTransformFeature.Describe(known))
                            .WithReferencePeak(known.Pixels.NominalPeak, ManagedInputBasisOrigin.Source);
                    }
                    if (!hasPreviewObservation && hasWorkingInput && projectContext is { WorkingEncoding: { } encoding, WorkingSemantics: { } semantics })
                    {
                        return ManagedInputInterpretation.Unavailable.WithProcessingBasis(encoding, semantics)
                            .WithReferencePeak(semantics.NominalPeakNits, ManagedInputBasisOrigin.Project);
                    }

                    return observation.Input.ResolveProjectBasis(projectContext);
                }
            }
        }
        internal double? ObservedProjectInputWhite => Volatile.Read(ref projectContext) is { } value ? value.InputSdrWhiteNits ?? value.SdrWhiteNits : Volatile.Read(ref observation).ProjectWhite;
        internal void ObserveProcessingSemantics(ManagedEffectProcessingSemantics? semantics, ManagedEffectProcessingSemantics? projectSemantics = null)
        {
            var previousProject = Interlocked.Exchange(ref observedProjectProcessingSemantics, projectSemantics);
            if (SameSemantics(Interlocked.Exchange(ref observedProcessingSemantics, semantics), semantics) && SameSemantics(previousProject, projectSemantics))
            {
                return;
            }

            OnPropertyChanged("InputInformation");
        }
        internal void ObserveInput(ManagedInputInterpretation input, double? projectInputWhite,
            ColorEncoding? projectEncoding = null, ColorEncoding? processingEncoding = null)
        {
            var previous = Volatile.Read(ref observation);
            var unchanged = SameInputInformation(previous.Input, input) && previous.ProjectWhite == projectInputWhite
                && Equals(previous.ProjectEncoding, projectEncoding) && Equals(previous.ProcessingEncoding, processingEncoding);

            // 最新の不変な入力情報を保持する。編集画面で直接表示しない値も含める。
            lock (projectContextGate)
            {
                observation = new(input, projectInputWhite, projectEncoding, processingEncoding);
                hasPreviewObservation = true;
            }
            if (unchanged)
            {
                return;
            }

            OnPropertyChanged("InputInformation");
            OnPropertyChanged("ToneValidationStatus");

        }
        private static bool SameSemantics(ManagedEffectProcessingSemantics? a, ManagedEffectProcessingSemantics? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null && a.ReferenceKind == b.ReferenceKind
            && a.ReferenceWhiteNits == b.ReferenceWhiteNits && a.NominalPeakNits == b.NominalPeakNits;
        private static bool SameInputInformation(ManagedInputInterpretation a, ManagedInputInterpretation b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }

            if (a.Availability != b.Availability || !Equals(a.CurrentEncoding, b.CurrentEncoding) || !SameSemantics(a.CurrentSemantics, b.CurrentSemantics)
                || a.IsModified != b.IsModified || a.BasisOrigin != b.BasisOrigin || a.DeclaredMaxCllNits != b.DeclaredMaxCllNits
                || a.EffectSdrWhiteNits != b.EffectSdrWhiteNits || a.ReferencePeakNits != b.ReferencePeakNits || a.ReferencePeakOrigin != b.ReferencePeakOrigin || a.Sources.Count != b.Sources.Count)
            {
                return false;
            }

            for (var i = 0; i < a.Sources.Count; i++)
            {
                var x = a.Sources[i];
                var y = b.Sources[i];
                if (ReferenceEquals(x, y))
                {
                    continue;
                }

                if (x.SourceId != y.SourceId || x.Kind != y.Kind || !x.AppliedEncoding.Equals(y.AppliedEncoding)
                    || !SameSemantics(x.AppliedSemantics, y.AppliedSemantics) || x.PlacementWhiteNits != y.PlacementWhiteNits
                    || x.DeclaredMaxCllNits != y.DeclaredMaxCllNits || !Equals(x.VideoColor, y.VideoColor)
                    || !Equals(x.ImageProfile, y.ImageProfile))
                {
                    return false;
                }
            }
            return true;
        }
        internal string EffectiveSourceTransferId => !IsDefault(SourceTransferId) ? SourceTransferId : DescribeKnownInput().Transfer;
        private (string Gamut, string Transfer, double Gamma) DescribeKnownInput(ManagedInputInterpretation? input = null)
        {
            return DescribeEncoding((input ?? ObservedInput).CurrentEncoding, ObservedInputDefinitions);
        }
        private (string Gamut, string Transfer, double Gamma) DescribeEncoding(ColorEncoding? encoding, IColorDefinitionView? definitions = null)
        {
            if (encoding is null)
            {
                return ("default", "default", 2.4);
            }

            if (encoding.IsCanonical)
            {
                return ("bt2020-d65", "linear", 1);
            }

            var catalog = YMM4ColorManagementPlugin.ColorModel.Presets.SharedColorPresetCatalog.GetBuiltIn();
            if (encoding.Definition!.Scope == DefinitionScope.Catalog && catalog.TryGetDocument(encoding.Definition.Id, out var doc)
                && doc.Digest == encoding.Definition.Digest
                && YMM4ColorManagementPlugin.ColorModel.Definitions.TypedColorDefinition.Read(doc) is YMM4ColorManagementPlugin.ColorModel.Definitions.EncodingDefinition rgb)
            {
                return (rgb.Primaries.Id, rgb.Transfer.Id, encoding.Parameters.TransferParameters.GetValueOrDefault("gamma", 2.4));
            }

            if (TryDescribeDefinition(encoding, definitions, out var working, out var transfer)
                || TryDescribeDefinition(encoding, WorkingDefinitionsFor(encoding), out working, out transfer))
            {
                return (working!.Primaries.Id, working.Transfer.Id, encoding.Parameters.TransferParameters.GetValueOrDefault("gamma", transfer!.Parameters.GetValueOrDefault("gamma")?.Default ?? 2.4));
            }

            return ("default", "icc", 2.4);
        }
        internal string EditorAxis(bool source, bool transfer)
        {
            var stored = source ? transfer ? SourceTransferId : SourceGamutId
                : transfer ? DestinationTransferId : DestinationGamutId;
            if (!(source ? UseAutomaticInputColor : UseTimelineOutput))
            {
                return stored;
            }

            var observed = Volatile.Read(ref observation);
            if (source && observed.MixedIcc)
            {
                return "mixed";
            }
            if (source && observed.IccProfile is not null)
            {
                return "icc";
            }

            if (source ? ObservedInput.Availability == InputInterpretationAvailability.Mixed : Volatile.Read(ref mixedTimelineSettings))
            {
                return "mixed";
            }

            var known = source ? DescribeKnownInput() : DescribeEncoding(EditorEncoding(false));
            var axis = transfer ? known.Transfer : known.Gamut;
            return IsDefault(axis) ? "unavailable" : axis;
        }
        private ColorEncoding? EditorEncoding(bool source)
        {
            var observed = Volatile.Read(ref observation);
            return source ? ObservedInput.CurrentEncoding : UseTimelineOutput ? TimelineOutputContext?.WorkingEncoding : Volatile.Read(ref projectContext)?.Encoding ?? observed.ProjectEncoding;
        }
        private IColorDefinitionView? WorkingDefinitionsFor(ColorEncoding? encoding)
        {
            var context = ObservedProjectContext;
            return encoding is not null && context is not null && encoding.Equals(context.WorkingEncoding)
                ? context.WorkingDefinitions : null;
        }
        private static ColorDefinitionDocument ReadDefinition(IColorDefinitionView definitions, EncodingReference reference)
        {
            if (definitions is YMM4ColorManagementPlugin.ColorModel.Catalog.ColorDefinitionView view)
            {
                return view.Resolve(reference);
            }

            var source = ColorDefinitionDocument.Read(definitions.Resolve(reference).Json);
            if (source.Reference(reference.Scope) != reference)
            {
                throw new System.IO.InvalidDataException("cst-editor-definition-mismatch");
            }

            return source;
        }
        private static bool TryDescribeDefinition(ColorEncoding? encoding, IColorDefinitionView? definitions,
            out EncodingDefinition? rgb, out TransferDefinition? transfer)
        {
            rgb = null;
            transfer = null;
            if (encoding?.Definition is not { } reference || definitions is null)
            {
                return false;
            }

            try
            {
                rgb = TypedColorDefinition.Read(ReadDefinition(definitions, reference)) as EncodingDefinition;
                transfer = rgb is null ? null : TypedColorDefinition.Read(ReadDefinition(definitions, rgb.Transfer)) as TransferDefinition;
                return rgb is not null && transfer is not null;
            }
            catch (Exception error) when (error is System.IO.InvalidDataException or ArgumentException or NotSupportedException
                or System.Text.Json.JsonException or KeyNotFoundException)
            {
                rgb = null;
                transfer = null;
                return false;
            }
        }
        internal string? TimelineAxisDisplayName(bool source, bool transfer, string id)
        {
            if (!(source ? UseAutomaticInputColor : UseTimelineOutput))
            {
                return null;
            }

            if (source && id == "icc" && Volatile.Read(ref observation).IccProfile is { } profile)
            {
                return profile.DisplayName ?? ColorSpaceTransformResources.UnnamedIccProfile;
            }

            var encoding = EditorEncoding(source);
            var definitions = source ? ObservedInputDefinitions : WorkingDefinitionsFor(encoding);
            if (!TryDescribeDefinition(encoding, definitions, out var rgb, out var curve))
            {
                if (!source)
                {
                    return null;
                }

                definitions = WorkingDefinitionsFor(encoding);
                if (!TryDescribeDefinition(encoding, definitions, out rgb, out curve))
                {
                    return null;
                }
            }
            var reference = transfer ? rgb!.Transfer : rgb!.Primaries;
            if (reference.Id != id)
            {
                return null;
            }

            try
            {
                return transfer ? curve!.Source.DisplayName : ReadDefinition(definitions!, reference).DisplayName;
            }
            catch (Exception error) when (error is System.IO.InvalidDataException or ArgumentException or NotSupportedException
                or System.Text.Json.JsonException or KeyNotFoundException)
            {
                return null;
            }
        }
        private IColorDefinitionView? ObservedInputDefinitions
        {
            get
            {
                lock (projectContextGate)
                {
                    return hasPreviewObservation ? observation.Definitions : knownInputColor?.Definitions;
                }
            }
        }
    }
}
