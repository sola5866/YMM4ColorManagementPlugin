using System.ComponentModel;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    internal sealed partial class CstManagedState
    {
        internal const string DefaultPresetId = "default";
        private static readonly ColorEffectInput Unavailable = new(ColorEffectInputAvailability.Unavailable,
            ColorEffectInputOrigin.Unknown, null, null, false, [], null, null, null, null, false);
        private ColorEffectInput observation = Unavailable;
        private double? observedWhite;
        private readonly object projectContextGate = new();
        private ColorEffectProject? projectContext;
        private long newestHostGeneration;
        private bool projectNotificationReceived;
        private long placementRevision;
        private bool hasWorkingInput;
        private ColorEffectEncoding? knownInputColor;
        private bool mixedTimelineSettings;
        private bool hasPreviewObservation;
        private bool isFace;
        private ColorEffectPreviewFrame? latestPreviewFrame;
        private readonly object toneGate = new();
        private readonly ColorSpaceTransformVideoEffect effect;
        private readonly CstManagedState? liveOwner;
        private readonly CstExecutionSnapshot? frozen;
        internal CstExecutionSnapshot Snapshot => frozen ?? effect.CaptureManagedExecution();
        internal bool PreserveInputEncoding => effect.PreserveInputEncoding;

        internal static CstManagedState For(ColorSpaceTransformVideoEffect effect) => effect.ManagedState;

        internal CstManagedState(ColorSpaceTransformVideoEffect effect)
        {
            this.effect = effect;
            effect.PropertyChanged += OnModelSettingsChanged;
        }

        private CstManagedState(CstManagedState owner, CstExecutionSnapshot snapshot)
        {
            effect = owner.effect;
            liveOwner = owner;
            frozen = snapshot;
            lock (owner.projectContextGate)
            {
                observation = owner.observation;
                observedWhite = owner.observedWhite;
                projectContext = owner.projectContext;
                hasWorkingInput = owner.hasWorkingInput;
                knownInputColor = owner.knownInputColor;
                mixedTimelineSettings = owner.mixedTimelineSettings;
                hasPreviewObservation = owner.hasPreviewObservation;
            }
        }

        internal CstManagedState Freeze() => frozen is null ? new(this, Snapshot) : this;

        private ColorEffectOwnerId? acceptedToneProject => Snapshot.Project is { } p ? new(p.Host, p.Project) : null;
        private MobiusToneMappingPlan? acceptedTone => CstToneState.Decode(Snapshot.Tone);
        private bool hasAcceptedTone => Snapshot.HasAccepted;
        private bool invalidSavedTone => Snapshot.InvalidSaved;
        private bool tonePreviewRejected => Snapshot.PreviewRejected;
        private long toneRevision => Snapshot.ToneRevision;
        private string? toneExecutionError => Snapshot.Error;
        private readonly object displayGate = new();
        private bool publishing;
        private bool displayDirty, pendingToneNotification;
        private void OnModelSettingsChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName is null || !EditableNames.Contains(args.PropertyName))
            {
                return;
            }

            PublishDisplay();
        }
        private void OnPropertyChanged(string name) => PublishDisplay(name);
        public bool ShowSourceGamma => EditorAxis(true, true) == "gamma";
        public bool ShowDestinationGamma => EditorAxis(false, true) == "gamma";
        public bool ShowInputSdr => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.ReferenceWhite);
        public bool ShowInputHlg => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Hlg);
        public bool ShowInputPq => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Pq);
        public bool ShowOutputPq => CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.Pq);
        public double EditorInputPqPeak
        {
            get => Planning.InputPqPeak(ObservedInput.ReferencePeakNits);
        }
        public double EditorOutputPqPeak
        {
            get => UseTimelineOutput ? TimelineOutputContext?.TimelineHdrTargetPeakNits ?? TimelineOutputContext?.Working?.NominalPeakNits ?? double.NaN : UseProjectPqPeak ? ObservedProjectContext?.HdrPeakNits ?? double.NaN : OutputPqPeakNits;
        }
        // ネイティブの ItemProperty はこれらの表示値を参照し、複数選択中に値が混在していても YMM4 の編集手順を保つ。
        // 表示する継承値や標準値と、実際に保存する設定値を別に保持する。
        public double EditorSourceGamma
        {
            get => SourceGammaIsInherited ? ObservedInput.Current?.Gamma ?? 2.4 : SourceGamma;
        }
        public double EditorDestinationGamma
        {
            get => DestinationGammaIsInherited ? TimelineOutputContext?.Working.Gamma ?? 2.4 : DestinationGamma;
        }
        internal bool SourceGammaIsInherited => UseAutomaticInputColor;
        internal bool DestinationGammaIsInherited => UseTimelineOutput;
        public double EditorInputWhite
        {
            get => ResolveInputWhite(ObservedInput, ObservedProjectInputWhite) ?? double.NaN;

        }

        public double EditorHlgPeak
        {
            get => UseAutomaticInputColor ? ObservedInput.Current?.HlgPeakNits ?? InheritedHlgPeakNits : InputHlgPeakNits;

        }
        public double EditorHlgGamma
        {
            get => UseAutomaticInputColor ? ObservedInput.Current?.HlgSystemGamma ?? InheritedHlgGamma : DisplayHlgGamma(true);

        }

        internal double InputWhiteNits => Planning.InputWhiteNits;

        internal double InputHlgPeakNits => Planning.InputHlgPeakNits;
        internal double InputHlgSystemGamma => Planning.InputHlgSystemGamma;

        internal double InputPqPeakNits => Planning.InputPqPeakNits;

        internal bool UseProjectPqPeak => Planning.UseProjectPqPeak;

        internal double OutputPqPeakNits => Planning.OutputPqPeakNits;

        internal bool UseAutomaticInputColor => Planning.UseAutomaticInputColor;

        internal string SourceGamutId => Planning.SourceGamutId;

        internal string SourceTransferId => Planning.SourceTransferId;

        internal double SourceGamma => Planning.SourceGamma;

        internal CstOutputTarget OutputTarget => Planning.OutputTarget;
        public bool UseTimelineOutput => OutputTarget == CstOutputTarget.Timeline;

        internal string DestinationGamutId => Planning.DestinationGamutId;

        internal string DestinationTransferId => Planning.DestinationTransferId;

        internal double DestinationGamma => Planning.DestinationGamma;

        internal bool EnableToneMapping => Planning.EnableToneMapping;

        internal ColorSpaceTransformToneMappingMode ToneMapping => Planning.ToneMapping;

        // 選択中の手法を切り替えても、手法ごとの値は保持する。
        public ColorSpaceTransformToneMappingMode EditorToneMapping
        {
            get => ToneMapping;
        }

        public bool ShowToneAutomatic => ToneMapping is ColorSpaceTransformToneMappingMode.Mobius or ColorSpaceTransformToneMappingMode.Clip;

        public bool ShowToneMobius => EditorToneMapping == ColorSpaceTransformToneMappingMode.Mobius;

        public bool ShowToneClip => RgbClipTone;

        internal bool UseAutomaticToneMapping => Planning.UseAutomaticToneMapping;

        internal ColorSpaceTransformGamutMappingMode GamutMapping => Planning.GamutMapping;

        public bool ShowGamutCompression => GamutMapping == ColorSpaceTransformGamutMappingMode.LuminancePreservingSoftCompression;

        [DefaultValue(80d)]
        internal double GamutCompressionStartPercent => Planning.GamutCompressionStartPercent;

        internal bool UseSourceTonePeak => Planning.UseSourceTonePeak;

        // 手動値は編集と JSON の読み込みで範囲を確認してから計画に渡す。
        [DefaultValue(1000d)]
        internal double ToneInputPeakNits => Planning.ToneInputPeakNits;
        [DefaultValue(100d)]
        internal double ToneOutputPeakNits => Planning.ToneOutputPeakNits;

        internal double ClippingLuminanceNits => Planning.ClippingLuminanceNits;
        [DefaultValue(50d)]
        internal double ToneKneeNits => Planning.ToneKneeNits;
        [DefaultValue(1d)]
        internal double ToneScale => Planning.ToneScale;
        [DefaultValue(0d)]
        internal double ToneChannelMixPercent => Planning.ToneChannelMixPercent;

        // 保存上の線形倍率と成分の混合比を保ったまま、UI 用の値へ換算する。
        internal double ToneExposure => Planning.ToneExposure;
        internal double ToneHighlightSaturation => Planning.ToneHighlightSaturation;
        public double EditorToneInputPeak
        {
            get => AutomaticValue(0, ToneInputPeakNits);

        }
        public double EditorToneOutputPeak
        {
            get => AutomaticValue(1, ToneOutputPeakNits);
        }
        public double EditorClippingLuminance
        {
            get => AutomaticValue(1, ClippingLuminanceNits);
        }
        public double EditorToneKnee
        {
            get => AutomaticValue(2, ToneKneeNits);
        }
        public double EditorToneExposure
        {
            get => AutomaticTone ? 0 : ToneExposure;
        }
        public double EditorToneSaturation
        {
            get => AutomaticTone ? 100 : ToneHighlightSaturation;
        }
        internal static bool IsDefault(string? value) => string.IsNullOrWhiteSpace(value) || value.Equals(DefaultPresetId, StringComparison.OrdinalIgnoreCase);
        private static string Normalize(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}
