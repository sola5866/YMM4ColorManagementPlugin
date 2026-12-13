using System.ComponentModel;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    // 実際の入力とプロジェクトを観測し、編集画面に渡す値を組み立てる。設定の所有者はエフェクト本体。
    internal sealed partial class CstManagedState : IColorEffectPreviewInputObserver
    {
        internal ColorEffectProject? ObservedProjectContext => Volatile.Read(ref projectContext);
        private ColorEffectProject? TimelineOutputContext
            => Volatile.Read(ref mixedTimelineSettings) ? null : ObservedProjectContext;
        internal void OnPlacementChanged(ColorEffectPlacement? placement)
        {
            if (placement is null)
            {
                DetachProject();
                return;
            }

            ObserveProject(placement.Project, placementRevision: placement.Revision, hasWorkingInput: placement.HasWorkingInput,
                isFace: placement.IncludesFacePlacement, knownInput: placement.KnownInputColor, mixedTimeline: placement.HasMixedTimelineSettings);
        }

        void IColorEffectPreviewInputObserver.OnPreviewInputs(ColorEffectPreviewFrame preview, long revision, ColorEffectPreviewInput? input)
        {
            if (input is null)
            {
                ClearAbsentFaceInput(revision, preview);
            }
            else
            {
                ObserveUpdate(input.Project, input.Input, input.InputSdrWhiteNits, revision, preview);
            }
        }

        internal bool ObserveProject(ColorEffectProject context, bool isNotification = true,
            long? placementRevision = null, bool hasWorkingInput = false, bool isFace = false,
            ColorEffectEncoding? knownInput = null, bool mixedTimeline = false)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.ProcessingGeneration <= 0 || context.Working is null || context.Output is null)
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
                    || knownInputColor != knownInput || mixedTimelineSettings != mixedTimeline);
                if (!changedPlacement && previous == context)
                {
                    return true;
                }
                // 本体側のこの入口は、確定済み計画の改訂番号を原子的に進めるだけ。
                // 本体の設定ロックは取得せず、コールバックも発行しない。
                effect.AdvanceCstToneRevision();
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
                effect.ResetCstTone();
            }

            OnPropertyChanged("InputInformation");
            OnPropertyChanged("Label");
            return true;
        }
        // 編集画面で有効な観測は通知に従って更新する。すでに受理された CPU 描画の条件は別に保持する。
        // projectContextGate の保持中にだけ呼び出す。
        private bool CanObserveUpdate(ColorEffectProject? context)
            => !projectNotificationReceived || context is not null && projectContext is { } current
                && context.Project == current.Project && context.Generation >= current.Generation
                && context.ProcessingGeneration >= current.ProcessingGeneration;
        private void ClearInputObservation()
        {
            observation = Unavailable;
            observedWhite = null;
            hasPreviewObservation = false;
            latestPreviewFrame = null;
        }

        internal bool ObserveUpdate(ColorEffectProject? context, ColorEffectInput input,
            double? projectWhite, long renderPlacementRevision = long.MaxValue, ColorEffectPreviewFrame? frame = null)
        {
            lock (projectContextGate)
            {
                if (!CanObserveUpdate(context) || renderPlacementRevision < placementRevision || !IsCurrentPreviewFrame(frame))
                {
                    return false;
                }
            }

            var revision = Snapshot.ToneRevision;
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

                changed = !hasPreviewObservation || observedWhite != projectWhite || !SameInput(observation, input);
                observation = input;
                observedWhite = projectWhite;
                hasPreviewObservation = true;
                latestPreviewFrame = frame;
            }
            var adopted = effect.AdoptCstManagedObservation(revision);
            if (changed || adopted)
            {
                PublishDisplay();
            }

            return true;
        }
        private bool IsCurrentPreviewFrame(ColorEffectPreviewFrame? frame) => frame is null
            || (latestPreviewFrame is not { } last
                || frame.Value.Root.HostGeneration > last.Root.HostGeneration
                || frame.Value.Root.HostGeneration == last.Root.HostGeneration && frame.Value.UpdateSequence >= last.UpdateSequence);

        internal void ClearAbsentFaceInput(long renderPlacementRevision, ColorEffectPreviewFrame frame)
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
        internal ColorEffectInput ObservedInput
        {
            get
            {
                lock (projectContextGate)
                {
                    if (!hasPreviewObservation && knownInputColor is { } known)
                    {
                        return FromEncoding(known, ColorEffectInputOrigin.Source);
                    }
                    if (!hasPreviewObservation && hasWorkingInput && projectContext is { } context)
                    {
                        return FromEncoding(context.Working, ColorEffectInputOrigin.Project);
                    }

                    if (observation.BasisOrigin == ColorEffectInputOrigin.Project && projectContext is { } current)
                    {
                        return observation with { Current = current.Output, ReferencePeakNits = current.HdrPeakNits };
                    }

                    return observation;
                }
            }
        }

        private static ColorEffectInput FromEncoding(ColorEffectEncoding encoding, ColorEffectInputOrigin origin)
            => Unavailable with { Availability = ColorEffectInputAvailability.Available, Current = encoding,
                ReferencePeakNits = encoding.NominalPeakNits, BasisOrigin = origin };

        internal double? ObservedProjectInputWhite
        {
            get
            {
                lock (projectContextGate)
                {
                    return projectContext is { } value ? value.InputSdrWhiteNits ?? value.SdrWhiteNits : observedWhite;
                }
            }
        }

        private static bool SameInput(ColorEffectInput previous, ColorEffectInput next)
            => previous == next || previous with { Sources = next.Sources } == next && previous.Sources.SequenceEqual(next.Sources);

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

            if (source ? ObservedInput.Availability == ColorEffectInputAvailability.Mixed : Volatile.Read(ref mixedTimelineSettings))
            {
                return "mixed";
            }

            var known = source ? ObservedInput.Current : TimelineOutputContext?.Working;
            var axis = transfer ? known?.TransferId : known?.GamutId;
            return IsDefault(axis) ? "unavailable" : axis!;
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

            var encoding = source ? ObservedInput.Current : TimelineOutputContext?.Working;
            if (encoding is null || (transfer ? encoding.TransferId : encoding.GamutId) != id)
            {
                return null;
            }
            return transfer ? encoding.TransferName : encoding.GamutName;
        }
    }
}
