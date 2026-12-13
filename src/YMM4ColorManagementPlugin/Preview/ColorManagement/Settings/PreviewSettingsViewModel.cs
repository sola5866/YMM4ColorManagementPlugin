using YMM4ColorManagementPlugin.Preview.ColorManagement.Localization;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Preview.ColorManagement;
using YukkuriMovieMaker.Commons;
using System.Globalization;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Settings
{
    public sealed class PreviewSettingsViewModel : Bindable
    {
        private readonly Func<PreviewToneMappingState, PreviewToneMappingState, PreviewToneMappingState> save;
        private readonly PreviewSettingsService? service;
        private readonly Func<WindowsPreviewFeatureState> readFeatureState;
        private readonly PreviewFeatureSettingsViewModel? features;
        private readonly Func<bool> readImageFailure;
        private PreviewToneMappingState working;
        private PreviewToneMappingState lastSaved;
        private bool isToneMappingAvailable;
        private string toneMappingStatusMessage = string.Empty;
        private bool hasInputError;
        private bool hasSettingsConflict;
        public object? Features => features;
        internal PreviewFeatureSettingsViewModel? FeatureSettings => features;

        public PreviewSettingsViewModel()
            : this(PreviewSettingsService.Current, features: new PreviewFeatureSettingsViewModel(
                PreviewFeatureSettingsService.Current,
                WindowsPreviewFeatureState.Read, PreviewFeatureSettingsService.Current.Snapshot.Preferences))
        {
        }

        internal PreviewSettingsViewModel(PreviewSettingsService service,
            Func<WindowsPreviewFeatureState>? featureState = null, PreviewFeatureSettingsViewModel? features = null, Func<bool>? imageFailure = null)
            : this(ReadInitial(service, features),
                (baseline, edited) => SaveSettings(service, baseline, edited, features),
                featureState, features, imageFailure, service)
        {
        }

        private static PreviewToneMappingState ReadInitial(PreviewSettingsService service, PreviewFeatureSettingsViewModel? features)
        {
            if (features is not null && !ReferenceEquals(features.Store.Owner, service))
            {
                throw new ArgumentException("Tone and feature drafts must use the same committed settings owner.");
            }

            var initial = service.Snapshot;
            features?.Accept(initial.Features, initial.Generation);
            return new(initial.Tone.Method, initial.Tone.DisplayPeakLuminanceNits, initial.Generation);
        }
        private static PreviewToneMappingState SaveSettings(PreviewSettingsService service,
            PreviewToneMappingState baseline, PreviewToneMappingState edited, PreviewFeatureSettingsViewModel? features)
        {
            if (!service.Commit(new(edited.Method, edited.DisplayPeakLuminanceNits), features?.Draft ?? service.Snapshot.Features,
                baseline.Generation, out var accepted, out var reason))
            {
                throw new InvalidOperationException(reason);
            }

            features?.Accept(accepted.Features, accepted.Generation);
            return new(accepted.Tone.Method, accepted.Tone.DisplayPeakLuminanceNits, accepted.Generation);
        }

        internal PreviewSettingsViewModel(PreviewToneMappingState initial,
            Action<PreviewToneMappingState>? save = null, Func<WindowsPreviewFeatureState>? featureState = null)
            : this(initial, (_, edited) => { save?.Invoke(edited); return edited; }, featureState, null) { }

        private PreviewSettingsViewModel(PreviewToneMappingState initial,
            Func<PreviewToneMappingState, PreviewToneMappingState, PreviewToneMappingState> save,
            Func<WindowsPreviewFeatureState>? featureState, PreviewFeatureSettingsViewModel? features,
            Func<bool>? imageFailure = null, PreviewSettingsService? service = null)
        {
            this.service = service;
            readImageFailure = imageFailure ?? (() => WindowsPreviewOwner.Current?.ImageFailed == true);
            this.features = features;
            if (features is not null)
            {
                features.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(PreviewFeatureSettingsViewModel.ColorDisplayEnabled))
                    {
                        RefreshRuntimeStatus();
                    }

                    OnPropertyChanged(nameof(CanDiscardChanges));
                };
            }

            this.save = save;
            readFeatureState = featureState ?? (() => features?.State ?? new WindowsPreviewFeatureState(
                PreviewCoreAvailability.Unavailable, false, PreviewEffectiveBehavior.NativeStandard,
                "core-unavailable", "unavailable"));
            lastSaved = working = PreviewToneMappingState.Normalize(initial);
            RefreshRuntimeStatus();
        }

        private bool HasDraftChanges => hasInputError || working != lastSaved || features?.HasChanges == true;
        public bool CanApply => !hasSettingsConflict;
        public bool CanDiscardChanges => hasSettingsConflict || HasDraftChanges;
        public bool HasSettingsConflict => hasSettingsConflict;
        internal void SetInputError(bool value)
        {
            if (hasInputError == value)
            {
                return;
            }

            hasInputError = value;
            OnPropertyChanged(nameof(CanDiscardChanges));
        }
        internal static IReadOnlyList<SettingOption> AlgorithmOptions =>
        [
            new("off", ColorManagedPreviewResources.PreviewToneMappingOff),
            new("luminance-ictcp-compression", ColorManagedPreviewResources.PreviewToneMappingAlgorithmLuminanceIctcpCompression),
            new("equivalent-white-rgb-scale", ColorManagedPreviewResources.PreviewToneMappingAlgorithmEquivalentWhiteRgbScale),
            new("bt2020-rgb-clip", ColorManagedPreviewResources.PreviewToneMappingAlgorithmBt2020RgbClip),
            new("hlg-reference-display-adaptation", ColorManagedPreviewResources.PreviewToneMappingAlgorithmHlgReferenceDisplayAdaptation),
        ];

        public string Method
        {
            get => working.Method;
            set
            {
                if (!IsToneMappingAvailable || !AlgorithmOptions.Any(option => option.Value == value))
                {
                    return;
                }

                if (working.Method == value)
                {
                    return;
                }

                working = PreviewToneMappingState.Normalize(working with
                {
                    Method = value
                });
                NotifySettingsChanged();
            }
        }

        public double DisplayPeakLuminanceNits
        {
            get => working.DisplayPeakLuminanceNits;
            set
            {
                if (!double.IsFinite(value) || value < PeakMinimum || value > PeakMaximum)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), IsHlgAlgorithm
                        ? ColorManagedPreviewResources.PreviewToneMappingHlgManualPeakValidation
                        : ColorManagedPreviewResources.PreviewToneMappingManualPeakValidation);
                }

                if (!IsPeakEnabled || working.DisplayPeakLuminanceNits == value)
                {
                    return;
                }

                working = working with
                {
                    DisplayPeakLuminanceNits = value
                };
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanDiscardChanges));
            }
        }

        public bool IsToneMappingAvailable
        {
            get => isToneMappingAvailable;
            private set
            {
                if (isToneMappingAvailable == value)
                {
                    return;
                }

                isToneMappingAvailable = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsPeakEnabled));
            }
        }
        public bool IsPeakEnabled => IsToneMappingAvailable && working.IsActive && working.IsSupported;
        private bool IsHlgAlgorithm => working.Method == "hlg-reference-display-adaptation";
        public double PeakMinimum => IsHlgAlgorithm ? 400 : 100;
        public double PeakMaximum => IsHlgAlgorithm ? 2000 : 10000;
        public double PeakDefault => PeakMinimum;

        public string ToneMappingStatusMessage
        {
            get => toneMappingStatusMessage;
            private set
            {
                if (string.Equals(toneMappingStatusMessage, value, StringComparison.Ordinal))
                {
                    return;
                }

                toneMappingStatusMessage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasToneMappingStatusMessage));
            }
        }

        public bool HasToneMappingStatusMessage => !string.IsNullOrEmpty(ToneMappingStatusMessage);

        private string ownerStatusMessage = string.Empty;
        public string OwnerStatusMessage => ownerStatusMessage;
        public bool HasOwnerStatusMessage => ownerStatusMessage.Length != 0;

        public string FeatureStatusMessage => features is not null && features.RestartMessage is { } message
            && message != OwnerStatusMessage && (!HasOwnerStatusMessage || message != features.ColorStatus)
            ? message : string.Empty;
        public bool HasFeatureStatusMessage => FeatureStatusMessage.Length != 0;

        public string ColorStatusMessage => HasOwnerStatusMessage ? OwnerStatusMessage : features?.ColorWarning ?? string.Empty;
        public bool HasColorStatusMessage => ColorStatusMessage.Length != 0;

        internal bool Save()
        {
            RefreshCommittedSettings();
            if (!CanApply)
            {
                return false;
            }

            try
            {
                working = save(lastSaved, working);
            }
            catch (InvalidOperationException error)
            {
                System.Diagnostics.Trace.TraceWarning("Preview settings were not applied: {0}", error.Message);
                RefreshCommittedSettings();
                return false;
            }
            lastSaved = working;
            NotifySettingsChanged();
            RefreshRuntimeStatus();
            return true;
        }

        internal void DiscardChanges()
        {
            SetInputError(false);
            if (service is not null)
            {
                AcceptCommittedSettings(service.Snapshot);
            }
            else
            {
                features?.Discard();
                working = lastSaved;
                NotifySettingsChanged();
            }

            RefreshRuntimeStatus();
        }

        internal void RefreshCommittedSettings()
        {
            if (service is null)
            {
                return;
            }

            var latest = service.Snapshot;
            if (latest.Generation == lastSaved.Generation)
            {
                return;
            }

            if (HasDraftChanges)
            {
                SetSettingsConflict(true);
            }
            else
            {
                AcceptCommittedSettings(latest);
            }
        }

        private void AcceptCommittedSettings(PreviewCommittedSettings latest)
        {
            lastSaved = working = new(latest.Tone.Method, latest.Tone.DisplayPeakLuminanceNits, latest.Generation);
            features?.Accept(latest.Features, latest.Generation);
            SetSettingsConflict(false);
            NotifySettingsChanged();
        }

        private void SetSettingsConflict(bool value)
        {
            if (hasSettingsConflict == value)
            {
                return;
            }

            hasSettingsConflict = value;
            OnPropertyChanged(nameof(HasSettingsConflict));
            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(CanDiscardChanges));
        }

        internal void RefreshRuntimeStatus()
        {
            features?.Refresh();
            var featureStatus = readFeatureState();
            var ownerStatus = WindowsPreviewOwner.Status;
            var ownerMessage = ownerStatus switch
            {
                WindowsPreviewOwnerStatus.Unavailable => ColorManagedPreviewResources.PreviewOwnerUnavailable,
                WindowsPreviewOwnerStatus.RestartRequired => ColorManagedPreviewResources.PreviewOwnerRestartRequired,
                WindowsPreviewOwnerStatus.RestartToActivate => ColorManagedPreviewResources.PreviewOwnerStartupRestart,
                _ => string.Empty,
            };
            if (ownerMessage.Length == 0 && readImageFailure())
            {
                ownerMessage = ColorManagedPreviewResources.PreviewImageGenerationFailed;
            }

            if (ownerStatusMessage != ownerMessage)
            {
                ownerStatusMessage = ownerMessage;
                OnPropertyChanged(nameof(OwnerStatusMessage));
                OnPropertyChanged(nameof(HasOwnerStatusMessage));
            }
            OnPropertyChanged(nameof(ColorStatusMessage));
            OnPropertyChanged(nameof(HasColorStatusMessage));
            OnPropertyChanged(nameof(FeatureStatusMessage));
            OnPropertyChanged(nameof(HasFeatureStatusMessage));
            var tone = PreviewToneMappingRuntimeStatus.Current;
            var toneApplied = tone.Apply;
            var toneReason = tone.Reason;
            IsToneMappingAvailable = features?.ColorDisplayEnabled != false && (featureStatus.ColorControlsAvailable ?? featureStatus.ColorAvailable);
            // トーンマッピングの状態表示には、プレビュー側が公開した判定を使う。編集中の値は適用後に反映する。
            ToneMappingStatusMessage = !IsToneMappingAvailable || toneApplied ? string.Empty : toneReason switch
            {
                "disabled-by-user" or "target-not-below-source" or "preview-not-observed" => string.Empty,
                "hlg-target-peak-invalid" => ColorManagedPreviewResources.PreviewToneMappingHlgManualPeakValidation,
                _ => ColorManagedPreviewResources.PreviewToneMappingStatusUnavailable,
            };
        }

        private void NotifySettingsChanged()
        {
            foreach (var name in new[] { nameof(Method), nameof(DisplayPeakLuminanceNits), nameof(IsPeakEnabled),
                nameof(PeakMinimum), nameof(PeakMaximum), nameof(PeakDefault), nameof(CanDiscardChanges) })
            {
                OnPropertyChanged(name);
            }
        }
    }
}
