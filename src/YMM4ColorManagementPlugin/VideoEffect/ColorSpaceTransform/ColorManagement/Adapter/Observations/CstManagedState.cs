using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Processing;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vortice.Direct2D1;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.ColorModel.Mathematics;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState
    {
        internal const string DefaultPresetId = "default";
        private sealed record InputObservation(ManagedInputInterpretation Input, double? ProjectWhite,
            ColorEncoding? ProjectEncoding, ColorEncoding? ProcessingEncoding, IColorDefinitionView? Definitions = null,
            IccRgbProfile? IccProfile = null, bool MixedIcc = false);
        private InputObservation observation = new(ManagedInputInterpretation.Unavailable, null, null, null);
        private ManagedEffectProcessingSemantics? observedProcessingSemantics;
        private ManagedEffectProcessingSemantics? observedProjectProcessingSemantics;
        private readonly object projectContextGate = new();
        private ManagedEffectProjectColorContext? projectContext;
        private long newestHostGeneration;
        private bool projectNotificationReceived;
        private long placementRevision;
        private bool hasWorkingInput;
        private RgbColorDescription? knownInputColor;
        private bool mixedTimelineSettings;
        private bool hasPreviewObservation;
        private bool isFace;
        private FrameStamp? latestPreviewFrame;
        private readonly object toneGate = new();
        private readonly CstEffectModel model;
        internal bool PreserveInputEncoding => model.PreserveInputEncoding;
        private CstManagedState? liveOwner;
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, CstManagedState> states = new();
        internal static CstManagedState For(object effect)
        {
            if (effect is CstManagedState frozen)
            {
                return frozen;
            }

            var state = states.GetValue(effect, static value => new(new CstEffectModel(value)));
            state.InitializeOnce();
            return state;
        }
        private CstManagedState(CstEffectModel model) => this.model = model;
        internal CstManagedState Freeze()
        {
            var frozen = model.Freeze();
            lock (projectContextGate)
            {
                return new(frozen)
                {
                    liveOwner = this,
                    observation = observation,
                    observedProcessingSemantics = observedProcessingSemantics,
                    observedProjectProcessingSemantics = observedProjectProcessingSemantics,
                    projectContext = projectContext,
                    newestHostGeneration = newestHostGeneration,
                    projectNotificationReceived = projectNotificationReceived,
                    placementRevision = placementRevision,
                    hasWorkingInput = hasWorkingInput,
                    hasPreviewObservation = hasPreviewObservation,
                    isFace = isFace,
                    latestPreviewFrame = latestPreviewFrame
                };
            }
        }
        private YMM4ColorManagementPlugin.PluginApi.Frames.HostObjectId? acceptedToneProject => model.Tone.Project is { } p ? new(p.Host, p.Project) : null;
        private MobiusToneMappingPlan? acceptedTone => model.Tone.Tone is { } p ? MobiusToneMappingPlan.Restore(p.Peak, p.Output, p.Knee, p.Scale, p.Coefficient, p.Mix, p.Mode) : null;
        private bool hasAcceptedTone => model.Tone.HasAccepted;
        private bool invalidSavedTone => model.Tone.InvalidSaved;
        private bool tonePreviewRejected => model.Tone.PreviewRejected;
        private long toneRevision => model.Snapshot.ToneRevision;
        private string? toneExecutionError => model.Tone.Error;
        private readonly object initializationGate = new(), displayGate = new();
        private int initialized;
        internal int InitializationCountForTests => Volatile.Read(ref initialized);
        private void InitializeOnce()
        {
            lock (initializationGate)
            {
                if (initialized != 0)
                {
                    return;
                }

                model.Notifications.PropertyChanged += OnModelSettingsChanged;
                Volatile.Write(ref initialized, 1);
            }
        }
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
        public bool ShowInputSdr => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(true, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.ReferenceWhite);
        public bool ShowInputHlg => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(true, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.Hlg);
        public bool ShowInputPq => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(true, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.Pq);
        public bool ShowOutputPq => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(false, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.Pq);
        public double EditorInputPqPeak
        {
            get => Planning.InputPqPeak(ObservedInput.ReferencePeakNits);
        }
        public double EditorOutputPqPeak
        {
            get => UseTimelineOutput ? TimelineOutputContext?.TimelineHdrTargetPeakNits ?? TimelineOutputContext?.WorkingSemantics?.NominalPeakNits ?? double.NaN : UseProjectPqPeak ? ObservedProjectContext?.HdrPeakNits ?? double.NaN : OutputPqPeakNits;
        }
        // ネイティブの ItemProperty はこれらの表示値を参照し、複数選択中に値が混在していても YMM4 の編集手順を保つ。
        // 表示する継承値や標準値と、実際に保存する設定値を別に保持する。
        public double EditorSourceGamma
        {
            get => SourceGammaIsInherited ? DescribeKnownInput().Gamma : SourceGamma;
        }
        public double EditorDestinationGamma
        {
            get => DestinationGammaIsInherited ? DescribeEncoding(EditorEncoding(false)).Gamma : DestinationGamma;
        }
        internal bool SourceGammaIsInherited => UseAutomaticInputColor;
        internal bool DestinationGammaIsInherited => UseTimelineOutput;
        public double EditorInputWhite
        {
            get => ResolveInputWhite(ObservedInput, ObservedProjectInputWhite) ?? double.NaN;

        }

        public double EditorHlgPeak
        {
            get => UseAutomaticInputColor ? ObservedInput.CurrentEncoding?.Parameters.HlgPeakNits ?? InheritedHlgPeakNits : InputHlgPeakNits;

        }
        public double EditorHlgGamma
        {
            get => UseAutomaticInputColor ? ObservedInput.CurrentEncoding?.Parameters.HlgSystemGamma ?? InheritedHlgGamma : DisplayHlgGamma(true);

        }

        internal double InputWhiteNits => model.InputWhiteNits;

        internal double InputHlgPeakNits => model.InputHlgPeakNits;
        internal double InputHlgSystemGamma => model.InputHlgSystemGamma;

        internal double InputPqPeakNits => model.InputPqPeakNits;

        internal bool UseProjectPqPeak => model.UseProjectPqPeak;

        internal double OutputPqPeakNits => model.OutputPqPeakNits;

        internal bool UseAutomaticInputColor => model.UseAutomaticInputColor;

        internal string SourceGamutId => model.SourceGamutId;

        internal string SourceTransferId => model.SourceTransferId;

        internal double SourceGamma => model.SourceGamma;

        internal CstOutputTarget OutputTarget => model.OutputTarget;
        public bool UseTimelineOutput => OutputTarget == CstOutputTarget.Timeline;

        internal string DestinationGamutId => model.DestinationGamutId;

        internal string DestinationTransferId => model.DestinationTransferId;

        internal double DestinationGamma => model.DestinationGamma;

        internal bool EnableToneMapping => model.EnableToneMapping;

        internal ColorSpaceTransformToneMappingMode ToneMapping => model.ToneMapping;

        // 選択中の手法を切り替えても、手法ごとの値は保持する。
        public ColorSpaceTransformToneMappingMode EditorToneMapping
        {
            get => ToneMapping;
        }

        public bool ShowToneAutomatic => ToneMapping is ColorSpaceTransformToneMappingMode.Mobius or ColorSpaceTransformToneMappingMode.Clip;

        public bool ShowToneMobius => EditorToneMapping == ColorSpaceTransformToneMappingMode.Mobius;

        public bool ShowToneClip => RgbClipTone;

        internal bool UseAutomaticToneMapping => model.UseAutomaticToneMapping;

        internal ColorSpaceTransformGamutMappingMode GamutMapping => model.GamutMapping;

        public bool ShowGamutCompression => GamutMapping == ColorSpaceTransformGamutMappingMode.LuminancePreservingSoftCompression;

        [DefaultValue(80d)]
        internal double GamutCompressionStartPercent => model.GamutCompressionStartPercent;

        internal bool UseSourceTonePeak => model.UseSourceTonePeak;

        // 手動値は編集と JSON の読み込みで範囲を確認してから計画に渡す。
        [DefaultValue(1000d)]
        internal double ToneInputPeakNits => model.ToneInputPeakNits;
        [DefaultValue(100d)]
        internal double ToneOutputPeakNits => model.ToneOutputPeakNits;

        internal double ClippingLuminanceNits => model.ClippingLuminanceNits;
        [DefaultValue(50d)]
        internal double ToneKneeNits => model.ToneKneeNits;
        [DefaultValue(1d)]
        internal double ToneScale => model.ToneScale;
        [DefaultValue(0d)]
        internal double ToneChannelMixPercent => model.ToneChannelMixPercent;

        // 保存上の線形倍率と成分の混合比を保ったまま、UI 用の値へ換算する。
        internal double ToneExposure => model.ToneExposure;
        internal double ToneHighlightSaturation => model.ToneHighlightSaturation;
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
