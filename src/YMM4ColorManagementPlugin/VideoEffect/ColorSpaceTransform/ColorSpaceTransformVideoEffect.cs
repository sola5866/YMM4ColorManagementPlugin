// YMM4 のエフェクト生成時にカラーマネジメント経路への接続を試し、接続できない場合は標準の処理器を有効にする。
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Connection;
using System.ComponentModel;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.ToneMapping;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;

using ToneSnapshot = (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
    (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
    (long Host, long Project)? Project);

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform
{
    [VideoEffect(
        nameof(ColorSpaceTransformResources.ColorSpaceTransformEffectName),
        [VideoEffectCategories.Filtering],
        ["HDR", "SDR", "ColorContext", "CST"],
        true,
        false,
        ResourceType = typeof(ColorSpaceTransformResources))]
    public sealed class ColorSpaceTransformVideoEffect : VideoEffectBase
    {
        private readonly CstEditableSettings editable;
        private readonly CstExecutionSettings executionSettings;
        private readonly CstDisplayObservations observations;
        private readonly CstHostConnection hostConnection;
        private JObject? unsupportedSavedSettings;
        private bool readCurrentSettings;
        private bool skipSavedEffect;
        internal JObject? UnresolvedToneSettings { get; private set; }
        internal JObject? UnresolvedGamutSettings { get; private set; }
        internal string? UnresolvedMappingId =>
            (UnresolvedToneSettings ?? UnresolvedGamutSettings)?["MethodId"]?.Value<string>();

        public ColorSpaceTransformVideoEffect() : this(preserveInputEncoding: false)
        {
        }

        internal ColorSpaceTransformVideoEffect(bool preserveInputEncoding)
        {
            PreserveInputEncoding = preserveInputEncoding;
            // 追加した CST の初期値。保存データの省略値と、独立エフェクトの内部設定は別に扱う。
            editable = preserveInputEncoding ? new() : new()
            {
                ToneMapping = ColorSpaceTransformToneMappingMode.Clip,
                RgbClipAutomatic = true,
                GamutMapping = ColorSpaceTransformGamutMappingMode.Clip
            };
            executionSettings = new CstExecutionSettings(this, toneGate);
            observations = new CstDisplayObservations(this, toneGate, name => OnPropertyChanged(name));
            hostConnection = new CstHostConnection(this, toneGate);
            PropertyChanged += OnSettingsPropertyChanged;
        }

        internal bool PreserveInputEncoding { get; }

        public override string Label
        {
            get
            {
                var name = ColorSpaceTransformResources.ColorSpaceTransformEffectName;
                if (skipSavedEffect)
                {
                    return $"{name} [{ColorSpaceTransformResources.UnsupportedSavedSettings}]";
                }

                return UnresolvedMappingId is { } id
                    ? $"{name} [{string.Format(ColorSpaceTransformResources.UnresolvedMapping, id)}]"
                    : $"{name} [{DescribeInput()} → {DescribeOutput()}]";
            }
        }

        internal void SetUnresolvedMappings(JObject? tone, JObject? gamut)
        {
            lock (toneGate)
            {
                UnresolvedToneSettings = tone;
                UnresolvedGamutSettings = gamut;
                InvalidateExecutionSettings(nameof(ToneMapping));
                OnPropertyChanged(nameof(Label));
            }
        }

        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices)
            => CstProcessorConnection.Create(this, devices);

        public override IEnumerable<string> CreateExoVideoFilters(
            int keyFrameIndex,
            ExoOutputDescription exoOutputDescription) => [];

        protected override IEnumerable<IAnimatable> GetAnimatables() => [];

        internal static void PrepareConnection() => CstProcessorConnection.PrepareConnection();

        internal static bool AssumeManagedEditorForTests
        {
            get => CstProcessorConnection.AssumeManagedEditorForTests;
            set => CstProcessorConnection.AssumeManagedEditorForTests = value;
        }

        internal void InitializeEditorAvailability() => CstProcessorConnection.InitializeEditorAvailability(this);

        // この境界は BCL 型だけを使うため、中核がない配布でも本体をロードできます。
        [EditorBrowsable(EditorBrowsableState.Never)]
        public (
            Func<(long SettingsRevision, long ToneRevision, string Settings, ToneSnapshot Tone, bool Standard, Func<string, object?> Plan)> Capture,
            Action<string, string?> PublishDisplay,
            Action<bool> RequireCommonTransform) BindColorManagedCst()
            => hostConnection.BindColorManagedCst();

        [Display(Name = nameof(ColorSpaceTransformResources.UseInputContextName), GroupName = nameof(ColorSpaceTransformResources.InputSection), Description = nameof(ColorSpaceTransformResources.UseInputContextDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 90)]
        [InputContextChoice(PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [JsonIgnore]
        public bool UseAutomaticInputColor
        {
            get => editable.UseDefaultInput;
            set => Set(ref editable.UseDefaultInput, value, nameof(UseAutomaticInputColor), nameof(EditorAutomaticInputColor), nameof(Label));
        }

        [Display(Name = nameof(ColorSpaceTransformResources.InputGamutName), GroupName = nameof(ColorSpaceTransformResources.InputSection), Description = nameof(ColorSpaceTransformResources.InputGamutDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 100)]
        [ColorPresetComboBox(ColorPresetEditorKind.Gamut, PropertyEditorSize = PropertyEditorSize.Normal)]
        [JsonIgnore]
        public string SourceGamutId
        {
            get => editable.SourceGamutId;
            set
            {
                Set(ref editable.SourceGamutId, Normalize(value, DefaultPresetId), nameof(SourceGamutId), nameof(Label));
            }
        }

        [Display(Name = nameof(ColorSpaceTransformResources.InputTransferName), GroupName = nameof(ColorSpaceTransformResources.InputSection), Description = nameof(ColorSpaceTransformResources.InputTransferDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 110)]
        [ColorPresetComboBox(ColorPresetEditorKind.Transfer, PropertyEditorSize = PropertyEditorSize.Normal)]
        [JsonIgnore]
        public string SourceTransferId
        {
            get => editable.SourceTransferId;
            set
            {
                Set(ref editable.SourceTransferId, Normalize(value, DefaultPresetId), nameof(SourceTransferId), nameof(Label));
            }
        }

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 120)]
        [GammaParameter(isSource: true, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowSourceGamma), true)]
        [JsonIgnore]
        public double SourceGamma
        {
            get => SourceGammaOverride ?? CstSettingsDocument.DefaultGamma;
            set => SourceGammaOverride = value;
        }

        [JsonIgnore, Browsable(false)]
        public double? SourceGammaOverride
        {
            get => editable.SourceGammaOverride;
            set => SetOptionalNumber(ref editable.SourceGammaOverride, value, nameof(SourceGamma), nameof(Label));
        }

        [Browsable(false), JsonIgnore]
        public bool EditorAutomaticInputColor
        {
            get => HasCstStandardObservation() || UseAutomaticInputColor;
            set
            {
                if (!HasCstStandardObservation())
                {
                    UseAutomaticInputColor = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)] public bool ShowSourceGamma => EditorAxis(true, true) == "gamma";
        [JsonIgnore, Browsable(false)]
        public bool ShowInputSdr => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.ReferenceWhite);
        [JsonIgnore, Browsable(false)] public bool ShowInputHlg => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Hlg);
        [JsonIgnore, Browsable(false)] public bool ShowInputPq => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Pq);

        [JsonIgnore, Browsable(false)] public bool ShowInputLinear => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Linear);
        [JsonIgnore, Browsable(false)] public bool ShowInputReferenceWhite => ShowInputSdr && !ShowInputLinear;

        [JsonIgnore, Browsable(false)] public bool ShowInputScene => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Scene);
        [JsonIgnore, Browsable(false)]
        public CstWhiteLuminanceMode SceneWhiteMode
        {
            get => editable.SceneWhiteMode;
            set => SetWhiteMode(ref editable.SceneWhiteMode, value, nameof(SceneWhiteMode));
        }

        [JsonIgnore, Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 131)]
        [InputLuminanceParameter(InputLuminanceKind.SceneWhite, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowInputScene), true)]
        public double SceneWhiteNits
        {
            get => editable.SceneWhiteNits; set => SetToneValue(ref editable.SceneWhiteNits, value, nameof(SceneWhiteNits));
        }

        [JsonIgnore, Browsable(false)]
        public CstWhiteLuminanceMode EditorSceneWhiteMode
        {
            get => UseAutomaticInputColor ? CstWhiteLuminanceMode.Automatic : SceneWhiteMode; set
            {
                if (!UseAutomaticInputColor && ShowInputScene)
                {
                    SceneWhiteMode = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 1, 1000)]
        public double EditorSceneWhiteNits
        {
            get => observations.Current.EditorSceneWhiteNits ?? (UseAutomaticInputColor || SceneWhiteMode == CstWhiteLuminanceMode.Automatic ? double.NaN : SceneWhiteNits);
            set
            {
                if (!UseAutomaticInputColor && ShowInputScene && SceneWhiteMode == CstWhiteLuminanceMode.Manual)
                {
                    SceneWhiteNits = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)]
        public CstWhiteLuminanceMode InputWhiteMode
        {
            get => editable.InputWhiteMode;
            set => SetWhiteMode(ref editable.InputWhiteMode, value, nameof(InputWhiteMode));
        }

        [JsonIgnore, Browsable(false)]
        public CstWhiteLuminanceMode EditorInputWhiteMode
        {
            get => EditorAutomaticInputColor ? CstWhiteLuminanceMode.Automatic : InputWhiteMode; set
            {
                if (!EditorAutomaticInputColor && ShowInputReferenceWhite)
                {
                    InputWhiteMode = value;
                }
            }
        }
        internal bool InputWhiteIsInherited => EditorAutomaticInputColor || InputWhiteMode == CstWhiteLuminanceMode.Automatic;

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 132)]
        [InputLuminanceParameter(InputLuminanceKind.White, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowInputReferenceWhite), true)]
        [JsonIgnore]
        public double InputWhiteNits
        {
            get => editable.InputWhiteNits; set => SetToneValue(ref editable.InputWhiteNits, value, nameof(InputWhiteNits));
        }

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 133)]
        [InputLuminanceParameter(InputLuminanceKind.HlgPeak, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowInputHlg), true)]
        [JsonIgnore]
        public double InputHlgPeakNits
        {
            get => InputHlgPeakNitsOverride ?? CstSettingsDocument.DefaultHlgPeakNits;
            set => InputHlgPeakNitsOverride = value;
        }

        [JsonIgnore, Browsable(false)]
        public double? InputHlgPeakNitsOverride
        {
            get => editable.InputHlgPeakNitsOverride;
            set => SetOptionalNumber(ref editable.InputHlgPeakNitsOverride, value, nameof(InputHlgPeakNits), nameof(ToneValidationStatus));
        }
        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 135)]
        [InputLuminanceParameter(InputLuminanceKind.HlgGamma, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowInputHlg), true)]
        [JsonIgnore]
        public double InputHlgSystemGamma
        {
            get => editable.InputHlgSystemGamma; set => SetToneValue(ref editable.InputHlgSystemGamma, value, nameof(InputHlgSystemGamma));
        }

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 136)]
        [InputLuminanceParameter(InputLuminanceKind.PqPeak, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowInputPq), true)]
        [JsonIgnore]
        public double InputPqPeakNits
        {
            get => editable.InputPqPeakNits; set => SetToneValue(ref editable.InputPqPeakNits, value, nameof(InputPqPeakNits));
        }

        [JsonIgnore, Browsable(false)]
        public bool UseSourceTonePeak
        {
            get => editable.UseSourceTonePeak; set => SetToneFlag(ref editable.UseSourceTonePeak, value, nameof(UseSourceTonePeak));
        }

        [JsonIgnore, Browsable(false)]
        public CstInputPeakSource InputPqPeakSource
        {
            get => UseSourceTonePeak ? CstInputPeakSource.Metadata : CstInputPeakSource.Manual;
            set
            {
                if (!Enum.IsDefined(value))
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                UseSourceTonePeak = value == CstInputPeakSource.Metadata;
                OnPropertyChanged(nameof(InputPqPeakSource));
            }
        }

        [JsonIgnore, Browsable(false)]
        public CstInputPeakSource EditorInputPeakSource
        {
            get => UseAutomaticInputColor ? CstInputPeakSource.Metadata : InputPqPeakSource; set
            {
                if (!UseAutomaticInputColor && ShowInputPq)
                {
                    InputPqPeakSource = value;
                }
            }
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", .001, 10000)]
        public double EditorInputPqPeak
        {
            get => observations.Current.EditorInputPqPeak ?? (UseAutomaticInputColor || UseSourceTonePeak ? double.NaN : InputPqPeakNits); set
            {
                if (!UseAutomaticInputColor && !UseSourceTonePeak && ShowInputPq)
                {
                    InputPqPeakNits = value;
                }
            }
        }

        [JsonIgnore, Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.InputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 132)]
        [InputLuminanceParameter(InputLuminanceKind.InputLinear, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowInputLinear), true)]
        public double InputLinearUnitNits
        {
            get => InputLinearUnitNitsOverride ?? CstSettingsDocument.DefaultLinearUnitNits;
            set => InputLinearUnitNitsOverride = value;
        }

        [JsonIgnore, Browsable(false)]
        public double? InputLinearUnitNitsOverride
        {
            get => editable.InputLinearUnitNitsOverride;
            set => SetOptionalNumber(ref editable.InputLinearUnitNitsOverride, value, nameof(InputLinearUnitNits), nameof(ToneValidationStatus));
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", .001, 10000)]
        public double EditorInputLinearUnitNits
        {
            get => observations.Current.EditorInputLinearUnitNits ?? (UseAutomaticInputColor ? double.NaN : InputLinearUnitNits); set
            {
                if (!UseAutomaticInputColor && ShowInputLinear)
                {
                    InputLinearUnitNits = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)]
        public CstHlgGammaMode InputHlgGammaMode
        {
            get => editable.InputHlgGammaMode;
            set
            {
                if (!Enum.IsDefined(value))
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                Set(ref editable.InputHlgGammaMode, value);
            }
        }

        internal double EffectiveInputHlgGamma => InputHlgGammaMode == CstHlgGammaMode.Automatic
            ? HlgSystemGammaFromPeak(InputHlgPeakNits) : InputHlgSystemGamma;

        [JsonIgnore, Browsable(false)]
        public CstHlgGammaMode EditorInputHlgGammaMode
        {
            get => UseAutomaticInputColor ? CstHlgGammaMode.Automatic : InputHlgGammaMode; set
            {
                if (!UseAutomaticInputColor && ShowInputHlg)
                {
                    InputHlgGammaMode = value;
                }
            }
        }

        // YMM4 の ItemProperty はこれらの表示用プロパティを参照し、複数選択で値が混在する場合も標準の編集手順を保つ。
        // 継承した値や標準経路の値を表示しても、独立した保存用プロパティに書き込まない。
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "", 1, 4)]
        public double EditorSourceGamma
        {
            get => observations.Current.EditorSourceGamma ?? (SourceGammaIsInherited ? double.NaN : SourceGamma); set
            {
                if (!SourceGammaIsInherited && ShowSourceGamma)
                {
                    SourceGamma = value;
                }
            }
        }

        internal bool SourceGammaIsInherited => UseAutomaticInputColor;

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 1, 10000)]
        public double EditorInputWhite
        {
            get => observations.Current.EditorInputWhite ?? (InputWhiteIsInherited ? double.NaN : InputWhiteNits);
            set
            {
                if (!InputWhiteIsInherited && ShowInputReferenceWhite)
                {
                    InputWhiteNits = value;
                }
            }
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 10, 10000)]
        public double EditorHlgPeak
        {
            get => observations.Current.EditorHlgPeak ?? (UseAutomaticInputColor ? double.NaN : InputHlgPeakNits);
            set
            {
                if (!UseAutomaticInputColor && ShowInputHlg)
                {
                    InputHlgPeakNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "", 0.5, 2)]
        public double EditorHlgGamma
        {
            get => observations.Current.EditorHlgGamma ?? (UseAutomaticInputColor ? double.NaN : DisplayHlgGamma(true));
            set
            {
                if (!UseAutomaticInputColor && ShowInputHlg && InputHlgGammaMode == CstHlgGammaMode.Manual)
                {
                    InputHlgSystemGamma = value;
                }
            }
        }

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 190)]
        [OutputTargetChoice(PropertyEditorSize = PropertyEditorSize.FullWidth), JsonIgnore]
        public CstOutputTarget OutputTarget
        {
            get => editable.OutputTarget;
            set
            {
                if (!Enum.IsDefined(value))
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                Set(ref editable.OutputTarget, value, nameof(OutputTarget), nameof(EditorOutputTarget), nameof(UseTimelineOutput), nameof(Label));
            }
        }
        [JsonIgnore, Browsable(false)] public bool UseTimelineOutput => OutputTarget == CstOutputTarget.Timeline;

        [Display(Name = nameof(ColorSpaceTransformResources.OutputGamutName), GroupName = nameof(ColorSpaceTransformResources.OutputSection), Description = nameof(ColorSpaceTransformResources.OutputGamutDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 200)]
        [ColorPresetComboBox(ColorPresetEditorKind.Gamut, PropertyEditorSize = PropertyEditorSize.Normal)]
        [JsonIgnore]
        public string DestinationGamutId
        {
            get => editable.DestinationGamutId;
            set
            {
                Set(ref editable.DestinationGamutId, Normalize(value, DefaultPresetId), nameof(DestinationGamutId), nameof(Label));
            }
        }

        [Display(Name = nameof(ColorSpaceTransformResources.OutputTransferName), GroupName = nameof(ColorSpaceTransformResources.OutputSection), Description = nameof(ColorSpaceTransformResources.OutputTransferDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 210)]
        [ColorPresetComboBox(ColorPresetEditorKind.Transfer, PropertyEditorSize = PropertyEditorSize.Normal)]
        [JsonIgnore]
        public string DestinationTransferId
        {
            get => editable.DestinationTransferId;
            set
            {
                Set(ref editable.DestinationTransferId, Normalize(value, DefaultPresetId), nameof(DestinationTransferId), nameof(Label));
            }
        }

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 220)]
        [GammaParameter(isSource: false, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowDestinationGamma), true)]
        [JsonIgnore]
        public double DestinationGamma
        {
            get => DestinationGammaOverride ?? CstSettingsDocument.DefaultGamma;
            set => DestinationGammaOverride = value;
        }

        [JsonIgnore, Browsable(false)]
        public double? DestinationGammaOverride
        {
            get => editable.DestinationGammaOverride;
            set => SetOptionalNumber(ref editable.DestinationGammaOverride, value, nameof(DestinationGamma), nameof(Label));
        }

        [Browsable(false), JsonIgnore]
        public CstOutputTarget EditorOutputTarget
        {
            get => HasCstStandardObservation() ? CstOutputTarget.Timeline : OutputTarget;
            set
            {
                if (!HasCstStandardObservation())
                {
                    OutputTarget = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)] public bool ShowDestinationGamma => EditorAxis(false, true) == "gamma";
        [JsonIgnore, Browsable(false)] public bool ShowOutputPq => CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.Pq);

        [JsonIgnore, Browsable(false)] public bool ShowOutputSdr => CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.ReferenceWhite);
        [JsonIgnore, Browsable(false)] public bool ShowOutputHlg => observations.Current.ShowOutputHlg ?? (CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.Hlg));

        [JsonIgnore, Browsable(false)] public bool ShowOutputLinear => CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.Linear);
        [JsonIgnore, Browsable(false)] public bool ShowOutputReferenceWhite => ShowOutputSdr && !ShowOutputLinear;

        [JsonIgnore, Browsable(false)]
        public CstWhiteLuminanceMode OutputWhiteMode
        {
            get => editable.OutputWhiteMode;
            set => SetWhiteMode(ref editable.OutputWhiteMode, value, nameof(OutputWhiteMode));
        }

        [JsonIgnore, Browsable(false)]
        public CstWhiteLuminanceMode EditorOutputWhiteMode
        {
            get => EditorOutputTarget == CstOutputTarget.Timeline ? CstWhiteLuminanceMode.Automatic : OutputWhiteMode; set
            {
                if (EditorOutputTarget == CstOutputTarget.Explicit && ShowOutputReferenceWhite)
                {
                    OutputWhiteMode = value;
                }
            }
        }
        internal bool OutputWhiteIsInherited => EditorOutputTarget == CstOutputTarget.Timeline || OutputWhiteMode == CstWhiteLuminanceMode.Automatic;

        [JsonIgnore, Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 225)]
        [InputLuminanceParameter(InputLuminanceKind.OutputWhite, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowOutputReferenceWhite), true)]
        public double OutputWhiteNits
        {
            get => editable.OutputWhiteNits; set => SetToneValue(ref editable.OutputWhiteNits, value, nameof(OutputWhiteNits));
        }
        [JsonIgnore, Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 226)]
        [InputLuminanceParameter(InputLuminanceKind.OutputHlgPeak, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowOutputHlg), true)]
        public double OutputHlgPeakNits
        {
            get => OutputHlgPeakNitsOverride ?? CstSettingsDocument.DefaultHlgPeakNits;
            set => OutputHlgPeakNitsOverride = value;
        }

        [JsonIgnore, Browsable(false)]
        public double? OutputHlgPeakNitsOverride
        {
            get => editable.OutputHlgPeakNitsOverride;
            set => SetOptionalNumber(ref editable.OutputHlgPeakNitsOverride, value, nameof(OutputHlgPeakNits), nameof(ToneValidationStatus));
        }
        [JsonIgnore, Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 228)]
        [InputLuminanceParameter(InputLuminanceKind.OutputHlgGamma, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowOutputHlg), true)]
        public double OutputHlgSystemGamma
        {
            get => editable.OutputHlgSystemGamma; set => SetToneValue(ref editable.OutputHlgSystemGamma, value, nameof(OutputHlgSystemGamma));
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 1, 10000)]
        public double EditorOutputWhite
        {
            get => observations.Current.EditorOutputWhite ?? (OutputWhiteIsInherited ? double.NaN : OutputWhiteNits); set
            {
                if (!OutputWhiteIsInherited && ShowOutputReferenceWhite)
                {
                    OutputWhiteNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 10, 10000)]
        public double EditorOutputHlgPeak
        {
            get => observations.Current.EditorOutputHlgPeak ?? (UseTimelineOutput ? double.NaN : OutputHlgPeakNits); set
            {
                if (!UseTimelineOutput && ShowOutputHlg)
                {
                    OutputHlgPeakNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "", .5, 2)]
        public double EditorOutputHlgGamma
        {
            get => observations.Current.EditorOutputHlgGamma ?? (UseTimelineOutput ? double.NaN : DisplayHlgGamma(false)); set
            {
                if (!UseTimelineOutput && ShowOutputHlg && OutputHlgGammaMode == CstHlgGammaMode.Manual)
                {
                    OutputHlgSystemGamma = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)]
        public bool UseProjectPqPeak
        {
            get => editable.UseProjectPqPeak; set => SetToneFlag(ref editable.UseProjectPqPeak, value, nameof(UseProjectPqPeak));
        }

        [Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 236)]
        [InputLuminanceParameter(InputLuminanceKind.OutputPqPeak, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowOutputPq), true)]
        [JsonIgnore]
        public double OutputPqPeakNits
        {
            get => editable.OutputPqPeakNits; set => SetToneValue(ref editable.OutputPqPeakNits, value, nameof(OutputPqPeakNits));
        }

        [JsonIgnore, Browsable(false)]
        public CstOutputPeakSource OutputPqPeakSource
        {
            get => UseProjectPqPeak ? CstOutputPeakSource.Project : CstOutputPeakSource.Manual;
            set
            {
                if (!Enum.IsDefined(value))
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                UseProjectPqPeak = value == CstOutputPeakSource.Project;
                OnPropertyChanged(nameof(OutputPqPeakSource));
            }
        }

        [JsonIgnore, Browsable(false)]
        public CstOutputPeakSource EditorOutputPeakSource
        {
            get => UseTimelineOutput ? CstOutputPeakSource.Project : OutputPqPeakSource; set
            {
                if (!UseTimelineOutput && ShowOutputPq)
                {
                    OutputPqPeakSource = value;
                }
            }
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 0, 10000)]
        public double EditorOutputPqPeak
        {
            get => observations.Current.EditorOutputPqPeak ?? (UseTimelineOutput || UseProjectPqPeak ? double.NaN : OutputPqPeakNits); set
            {
                if (!UseTimelineOutput && !UseProjectPqPeak && ShowOutputPq)
                {
                    OutputPqPeakNits = value;
                }
            }
        }

        [JsonIgnore, Display(Name = null, GroupName = nameof(ColorSpaceTransformResources.OutputSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 225)]
        [InputLuminanceParameter(InputLuminanceKind.OutputLinear, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowOutputLinear), true)]
        public double OutputLinearUnitNits
        {
            get => OutputLinearUnitNitsOverride ?? CstSettingsDocument.DefaultLinearUnitNits;
            set => OutputLinearUnitNitsOverride = value;
        }

        [JsonIgnore, Browsable(false)]
        public double? OutputLinearUnitNitsOverride
        {
            get => editable.OutputLinearUnitNitsOverride;
            set => SetOptionalNumber(ref editable.OutputLinearUnitNitsOverride, value, nameof(OutputLinearUnitNits), nameof(ToneValidationStatus));
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", .001, 10000)]
        public double EditorOutputLinearUnitNits
        {
            get => observations.Current.EditorOutputLinearUnitNits ?? (UseTimelineOutput ? double.NaN : OutputLinearUnitNits); set
            {
                if (!UseTimelineOutput && ShowOutputLinear)
                {
                    OutputLinearUnitNits = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)]
        public CstHlgGammaMode OutputHlgGammaMode
        {
            get => editable.OutputHlgGammaMode;
            set
            {
                if (!Enum.IsDefined(value))
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                Set(ref editable.OutputHlgGammaMode, value);
            }
        }

        internal double EffectiveOutputHlgGamma => OutputHlgGammaMode == CstHlgGammaMode.Automatic
            ? HlgSystemGammaFromPeak(OutputHlgPeakNits) : OutputHlgSystemGamma;

        [JsonIgnore, Browsable(false)]
        public CstHlgGammaMode EditorOutputHlgGammaMode
        {
            get => UseTimelineOutput ? CstHlgGammaMode.Automatic : OutputHlgGammaMode; set
            {
                if (!UseTimelineOutput && ShowOutputHlg)
                {
                    OutputHlgGammaMode = value;
                }
            }
        }

        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "", 1, 4)]
        public double EditorDestinationGamma
        {
            get => observations.Current.EditorDestinationGamma ?? (DestinationGammaIsInherited ? double.NaN : DestinationGamma); set
            {
                if (!DestinationGammaIsInherited && ShowDestinationGamma)
                {
                    DestinationGamma = value;
                }
            }
        }
        internal bool DestinationGammaIsInherited => UseTimelineOutput;

        [Browsable(false)]
        [JsonIgnore]
        public bool EnableToneMapping
        {
            get => editable.ToneMapping != ColorSpaceTransformToneMappingMode.None;
            set => ToneMapping = value ? editable.ToneMapping == ColorSpaceTransformToneMappingMode.None ? ColorSpaceTransformToneMappingMode.Mobius : editable.ToneMapping : ColorSpaceTransformToneMappingMode.None;
        }

        [Display(Name = nameof(ColorSpaceTransformResources.ToneMappingName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), Description = nameof(ColorSpaceTransformResources.ToneMappingDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 300)]
        [EnumComboBox(EnumComboBoxItemOrderRule.DisplayOrder, PropertyEditorSize = PropertyEditorSize.Normal)]
        [JsonIgnore]
        public ColorSpaceTransformToneMappingMode ToneMapping
        {
            get => editable.ToneMapping;
            set
            {
                lock (toneGate)
                {
                    if (UnresolvedToneSettings is not null)
                    {
                        SetUnresolvedMappings(null, UnresolvedGamutSettings);
                    }
                    Set(ref editable.ToneMapping, value, nameof(ToneMapping), nameof(Label), nameof(ToneValidationStatus));
                    foreach (var name in new[] { nameof(EnableToneMapping), nameof(EditorToneMapping), nameof(UseAutomaticToneMapping), nameof(ShowToneAutomatic), nameof(ShowToneMobius), nameof(ShowToneClip) })
                    {
                        OnPropertyChanged(name);
                    }
                }
            }
        }

        // 手法の切り替え時は選択値だけを変え、手法ごとの設定を保持する。
        [JsonIgnore, Browsable(false)]
        public ColorSpaceTransformToneMappingMode EditorToneMapping
        {
            get => ToneMapping; set => ToneMapping = value;
        }

        [JsonIgnore, Browsable(false)]
        public bool ShowToneAutomatic => ToneMapping is ColorSpaceTransformToneMappingMode.Mobius or ColorSpaceTransformToneMappingMode.Clip;

        [JsonIgnore, Browsable(false)]
        public bool ShowToneMobius => EditorToneMapping == ColorSpaceTransformToneMappingMode.Mobius;

        [JsonIgnore, Browsable(false)]
        public bool ShowToneClip => RgbClipTone;

        [JsonIgnore]
        [Display(Name = nameof(ColorSpaceTransformResources.ToneAutomaticName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 305)]
        [ToggleSlider(PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneAutomatic), true)]
        public bool UseAutomaticToneMapping
        {
            get => ToneMapping == ColorSpaceTransformToneMappingMode.Mobius ? MobiusAutomatic : ToneMapping == ColorSpaceTransformToneMappingMode.Clip && RgbClipAutomatic;
            set
            {
                if (ToneMapping == ColorSpaceTransformToneMappingMode.Mobius)
                {
                    MobiusAutomatic = value;
                }
                else if (ToneMapping == ColorSpaceTransformToneMappingMode.Clip)
                {
                    RgbClipAutomatic = value;
                }
            }
        }

        [JsonIgnore, Browsable(false)]
        public bool MobiusAutomatic
        {
            get => editable.MobiusAutomatic; set => SetToneFlag(ref editable.MobiusAutomatic, value, nameof(MobiusAutomatic));
        }
        [JsonIgnore, Browsable(false)]
        public bool RgbClipAutomatic
        {
            get => editable.RgbClipAutomatic; set => SetToneFlag(ref editable.RgbClipAutomatic, value, nameof(RgbClipAutomatic));
        }

        internal bool AutomaticTone => EnableToneMapping && UseAutomaticToneMapping;
        internal bool RgbClipTone => ToneMapping == ColorSpaceTransformToneMappingMode.Clip;

        // 変換計画が扱う手動値は、編集時に範囲内に収め、JSON の読み込み時は同じ範囲で検証する。
        [Display(Name = nameof(ColorSpaceTransformResources.ToneInputPeakName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), Description = nameof(ColorSpaceTransformResources.ToneInputPeakDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 330)]
        [ToneParameter("F3", "nit", .001, 10000, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(1000d)]
        [JsonIgnore]
        public double ToneInputPeakNits
        {
            get => editable.ToneInputPeakNits; set => SetToneValue(ref editable.ToneInputPeakNits, value, nameof(ToneInputPeakNits));
        }
        [Display(Name = nameof(ColorSpaceTransformResources.ToneOutputPeakName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), Description = nameof(ColorSpaceTransformResources.ToneOutputPeakDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 340)]
        [ToneParameter("F3", "nit", 0, 10000, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(100d)]
        [JsonIgnore]
        public double ToneOutputPeakNits
        {
            get => editable.ToneOutputPeakNits; set => SetToneValue(ref editable.ToneOutputPeakNits, value, nameof(ToneOutputPeakNits));
        }

        [Display(Name = nameof(ColorSpaceTransformResources.ClippingLuminanceName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 340)]
        [ToneParameter("F3", "nit", 0, 10000, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneClip), true)]
        [JsonIgnore]
        public double ClippingLuminanceNits
        {
            get => editable.ClippingLuminanceNits;
            set => SetToneValue(ref editable.ClippingLuminanceNits, value, nameof(ClippingLuminanceNits));
        }
        [Display(Name = nameof(ColorSpaceTransformResources.ToneKneeName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), Description = nameof(ColorSpaceTransformResources.ToneKneeDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 350)]
        [ToneParameter("F3", "nit", 0, 10000, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(50d)]
        [JsonIgnore]
        public double ToneKneeNits
        {
            get => editable.ToneKneeNits; set => SetToneValue(ref editable.ToneKneeNits, value, nameof(ToneKneeNits));
        }
        [Browsable(false)]
        [DefaultValue(1d)]
        [JsonIgnore]
        public double ToneScale
        {
            get => editable.ToneScale; set => SetToneValue(ref editable.ToneScale, value, nameof(ToneScale));
        }
        [Browsable(false)]
        [DefaultValue(0d)]
        [JsonIgnore]
        public double ToneChannelMixPercent
        {
            get => editable.ToneChannelMixPercent; set => SetToneValue(ref editable.ToneChannelMixPercent, value, nameof(ToneChannelMixPercent));
        }

        // UI は線形倍率を EV、成分の混合比を百分率で編集する。保存値の定義は維持する。
        [JsonIgnore, Display(Name = nameof(ColorSpaceTransformResources.ToneScaleName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), Description = nameof(ColorSpaceTransformResources.ToneScaleDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 325)]
        [ToneParameter("F2", "EV", -16, 16, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        public double ToneExposure
        {
            get => Math.Log2(ToneScale); set
            {
                if (double.IsFinite(value))
                {
                    ToneScale = Math.Pow(2, Math.Clamp(value, -16, 16));
                }
            }
        }
        [JsonIgnore, Display(Name = nameof(ColorSpaceTransformResources.ToneChannelMixName), GroupName = nameof(ColorSpaceTransformResources.ToneSection), ResourceType = typeof(ColorSpaceTransformResources), Order = 370)]
        [ToneParameter("F1", "%", 0, 100, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        public double ToneHighlightSaturation
        {
            get => 100 - ToneChannelMixPercent; set
            {
                if (double.IsFinite(value))
                {
                    ToneChannelMixPercent = 100 - Math.Clamp(value, 0, 100);
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", .001, 10000)]
        public double EditorToneInputPeak
        {
            get => observations.Current.EditorToneInputPeak ?? (AutomaticTone ? double.NaN : ToneInputPeakNits);
            set
            {
                if (!AutomaticTone)
                {
                    ToneInputPeakNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 0, 10000)]
        public double EditorToneOutputPeak
        {
            get => observations.Current.EditorToneOutputPeak ?? (AutomaticTone ? double.NaN : ToneOutputPeakNits); set
            {
                if (!AutomaticTone)
                {
                    ToneOutputPeakNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 0, 10000)]
        public double EditorClippingLuminance
        {
            get => observations.Current.EditorClippingLuminance ?? (AutomaticTone ? double.NaN : ClippingLuminanceNits); set
            {
                if (!AutomaticTone)
                {
                    ClippingLuminanceNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F3", "nit", 0, 10000)]
        public double EditorToneKnee
        {
            get => observations.Current.EditorToneKnee ?? (AutomaticTone ? double.NaN : ToneKneeNits); set
            {
                if (!AutomaticTone)
                {
                    ToneKneeNits = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F2", "EV", -16, 16)]
        public double EditorToneExposure
        {
            get => AutomaticTone ? 0 : ToneExposure; set
            {
                if (!AutomaticTone)
                {
                    ToneExposure = value;
                }
            }
        }
        [JsonIgnore, Browsable(false), TextBoxSlider("F1", "%", 0, 100)]
        public double EditorToneSaturation
        {
            get => AutomaticTone ? 100 : ToneHighlightSaturation; set
            {
                if (!AutomaticTone)
                {
                    ToneHighlightSaturation = value;
                }
            }
        }

        [Display(Name = nameof(ColorSpaceTransformResources.GamutMappingName), GroupName = nameof(ColorSpaceTransformResources.GamutSection), Description = nameof(ColorSpaceTransformResources.GamutMappingDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 410)]
        [EnumComboBox(EnumComboBoxItemOrderRule.DisplayOrder, PropertyEditorSize = PropertyEditorSize.Normal)]
        [JsonIgnore]
        public ColorSpaceTransformGamutMappingMode GamutMapping
        {
            get => editable.GamutMapping;
            set
            {
                lock (toneGate)
                {
                    if (UnresolvedGamutSettings is not null)
                    {
                        SetUnresolvedMappings(UnresolvedToneSettings, null);
                    }
                    Set(ref editable.GamutMapping, value, nameof(GamutMapping), nameof(ShowGamutCompression), nameof(Label));
                }
            }
        }

        [JsonIgnore, Browsable(false)]
        public bool ShowGamutCompression => GamutMapping == ColorSpaceTransformGamutMappingMode.LuminancePreservingSoftCompression;

        [Display(Name = nameof(ColorSpaceTransformResources.GamutCompressionStartName), GroupName = nameof(ColorSpaceTransformResources.GamutSection), Description = nameof(ColorSpaceTransformResources.GamutCompressionStartDescription), ResourceType = typeof(ColorSpaceTransformResources), Order = 420)]
        [TextBoxSlider("F1", "%", 0, 99, PropertyEditorSize = PropertyEditorSize.Normal)]
        [ShowPropertyEditorWhen(nameof(ShowGamutCompression), true)]
        [DefaultValue(80d)]
        [JsonIgnore]
        public double GamutCompressionStartPercent
        {
            get => editable.GamutCompressionStartPercent;
            set => Set(ref editable.GamutCompressionStartPercent, CstNumericSettings.BoundNumeric(nameof(GamutCompressionStartPercent), value, editable.GamutCompressionStartPercent), nameof(GamutCompressionStartPercent));
        }

        private readonly object toneGate = new();

        internal static (double Minimum, double Maximum) NumericRange(string property)
            => CstNumericSettings.NumericRange(property);

        private void SetOptionalNumber(ref double? field, double? value, string effectiveName, string dependentName,
            [System.Runtime.CompilerServices.CallerMemberName] string propertyName = "")
        {
            lock (toneGate)
            {
                if (value is double number)
                {
                    if (!double.IsFinite(number))
                    {
                        return;
                    }

                    var (minimum, maximum) = NumericRange(effectiveName);
                    value = Math.Clamp(number, minimum, maximum);
                }

                Set(ref field, value, propertyName, effectiveName, dependentName);
            }
        }

        private void SetToneValue(ref double field, double value, string name)
        {
            lock (toneGate)
            {
                value = CstNumericSettings.BoundNumeric(name, value, field);
                if (field.Equals(value))
                {
                    return;
                }

                Set(ref field, value, name, nameof(ToneValidationStatus));
            }
        }
        private void SetToneFlag(ref bool field, bool value, string name)
        {
            lock (toneGate)
            {
                if (field == value)
                {
                    return;
                }

                Set(ref field, value, name, nameof(ToneValidationStatus));
            }
        }

        internal const string DefaultPresetId = "default";

        internal const double InheritedHlgPeakNits = 1000;
        internal const double InheritedHlgGamma = 1.2;

        internal static bool IsDefault(string? value) => string.IsNullOrWhiteSpace(value) || value.Equals(DefaultPresetId, StringComparison.OrdinalIgnoreCase);
        private static string Normalize(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

        private void SetWhiteMode(ref CstWhiteLuminanceMode field, CstWhiteLuminanceMode value, string name)
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            lock (toneGate)
            {
                if (field == value)
                {
                    return;
                }

                Set(ref field, value, name);
            }
        }

        private double DisplayHlgGamma(bool source)
        {
            try
            {
                return source ? EffectiveInputHlgGamma : EffectiveOutputHlgGamma;
            }
            catch (ArgumentException) { return double.NaN; }
        }

        private static double HlgSystemGammaFromPeak(double peakNits)
            => Processing.HlgDisplayParameters.SystemGammaFromPeak(peakNits);

        [JsonProperty("Settings", ObjectCreationHandling = ObjectCreationHandling.Replace, NullValueHandling = NullValueHandling.Ignore)]
        private JObject? SavedSettings
        {
            get => skipSavedEffect ? (JObject?)unsupportedSavedSettings?.DeepClone() : CstSettingsSerialization.Capture(this);
            set
            {
                readCurrentSettings = CstSettingsSerialization.TryRestore(this, value);
                unsupportedSavedSettings = readCurrentSettings ? null : value;
            }
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            readCurrentSettings = false;
            unsupportedSavedSettings = null;
            lock (toneGate)
            {
                UpdateColorDisplay(new());
            }
        }
        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            // IsEnabled と Settings のどちらが先に読まれても、旧設定の CST は処理対象に含めない。
            skipSavedEffect = !readCurrentSettings;
            if (skipSavedEffect)
            {
                IsEnabled = false;
            }

            OnPropertyChanged(nameof(InputInformation));
            OnPropertyChanged(nameof(Label));
        }

        internal CstSettingsDocument CaptureExecutionSettings(out long revision)
            => executionSettings.CaptureExecutionSettings(out revision);

        internal (long SettingsRevision, long ToneRevision, CstSettingsDocument Settings) CaptureManagedSettings()
            => executionSettings.CaptureManagedSettings();

        internal ((long SettingsRevision, long ToneRevision, CstSettingsDocument Settings) Settings,
            (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
             (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone,
             (long Host, long Project)? Project) Tone, bool Standard) CaptureManagedExecution()
            => executionSettings.CaptureManagedExecution();

        private void InvalidateExecutionSettings(string? property)
            => executionSettings.InvalidateExecutionSettings(property);

        public (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error,
            (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone, (long Host, long Project)? Project) GetCstToneState()
            => executionSettings.GetCstToneState();

        public void AdvanceCstToneRevision()
            => executionSettings.AdvanceCstToneRevision();

        internal (CstSettingsDocument Settings, (long Revision, bool HasAccepted, bool InvalidSaved, bool PreviewRejected, string? Error, (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? Tone, (long Host, long Project)? Project) Tone) CaptureExecutionState()
            => executionSettings.CaptureExecutionState();

        public bool AcceptCstTone(long revision, (long Host, long Project)? project, (float Peak, float Output, float Knee, float Scale, float Coefficient, float Mix, int Mode)? tone)
            => executionSettings.AcceptCstTone(revision, project, tone);

        public bool RejectCstTone(long revision, string error, bool previewRejected)
            => executionSettings.RejectCstTone(revision, error, previewRejected);

        public void ResetCstTone()
            => executionSettings.ResetCstTone();

        public bool HasCstStandardObservation()
            => executionSettings.HasCstStandardObservation();

        public bool AdoptCstManagedObservation(long revision)
            => executionSettings.AdoptCstManagedObservation(revision);

        internal void ActivateStandardObservation()
            => executionSettings.ActivateStandardObservation();

        public void ClearCstManagedObservation()
            => executionSettings.ClearCstManagedObservation();

        internal void UpdateColorDisplay(CstDisplayValues value, string? notification = null)
            => observations.UpdateColorDisplay(value, notification);

        internal void SetCstManagedDisplay(CstDisplayValues value, string? notification)
            => observations.UpdateRoutedColorDisplay(value, requiresStandard: false, notification);

        internal string EditorAxis(bool source, bool transfer) => observations.EditorAxis(source, transfer);
        internal string? SourceIccProfileKey => observations.SourceIccProfileKey;

        internal string? TimelineAxisDisplayName(bool source, bool transfer, string id)
            => observations.TimelineAxisDisplayName(source, transfer, id);
        private string DescribeInput() => observations.DescribeSpace(true);
        private string DescribeOutput() => observations.DescribeSpace(false);
        internal static string PresetDisplayName(string id) => CstDisplayObservations.PresetDisplayName(id);
        internal string ToneValidationStatus => observations.ToneValidationStatus;
        internal void PublishStandardDisplay(string? executionError = null) => observations.PublishStandardDisplay(executionError);

        [JsonIgnore]
        [Browsable(false)]
        public string InputInformation => observations.InputInformation;

        private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (skipSavedEffect && args.PropertyName == nameof(IsEnabled) && IsEnabled)
            {
                IsEnabled = false;
                return;
            }

            InvalidateExecutionSettings(args.PropertyName);
            if (HasCstStandardObservation() && (args.PropertyName is null || CstEditableProperties.Names.Contains(args.PropertyName)))
            {
                PublishStandardDisplay();
            }

            if (args.PropertyName is not (nameof(InputInformation) or nameof(UseAutomaticInputColor)
                or nameof(SourceTransferId) or nameof(UseTimelineOutput) or nameof(DestinationTransferId)
                or nameof(SceneWhiteMode) or nameof(SceneWhiteNits) or nameof(SourceGamma) or nameof(DestinationGamma) or nameof(InputWhiteMode) or nameof(OutputWhiteMode) or nameof(InputWhiteNits) or nameof(InputLinearUnitNits) or nameof(OutputLinearUnitNits)
                or nameof(InputHlgGammaMode) or nameof(OutputHlgGammaMode) or nameof(InputHlgPeakNits) or nameof(InputHlgSystemGamma)
                or nameof(InputPqPeakNits) or nameof(OutputPqPeakNits) or nameof(UseSourceTonePeak) or nameof(UseProjectPqPeak)
                or nameof(ToneMapping) or nameof(ToneScale) or nameof(ToneChannelMixPercent) or nameof(ToneInputPeakNits)
                or nameof(MobiusAutomatic) or nameof(RgbClipAutomatic) or nameof(OutputWhiteNits) or nameof(OutputHlgPeakNits) or nameof(OutputHlgSystemGamma) or nameof(InputHlgSystemGamma) or nameof(ToneOutputPeakNits) or nameof(ClippingLuminanceNits) or nameof(ToneKneeNits) or nameof(EnableToneMapping)))
            {
                return;
            }

            foreach (var name in new[] { nameof(ShowInputScene), nameof(EditorSceneWhiteNits), nameof(EditorSceneWhiteMode), nameof(ShowSourceGamma), nameof(ShowDestinationGamma), nameof(ShowInputSdr), nameof(ShowInputHlg),
                nameof(EditorSourceGamma), nameof(EditorDestinationGamma), nameof(EditorInputWhite), nameof(EditorInputWhiteMode), nameof(EditorOutputWhiteMode),
                nameof(ShowInputLinear), nameof(ShowOutputLinear), nameof(ShowInputReferenceWhite), nameof(ShowOutputReferenceWhite), nameof(EditorInputLinearUnitNits), nameof(EditorOutputLinearUnitNits), nameof(EditorInputHlgGammaMode), nameof(EditorOutputHlgGammaMode), nameof(EditorHlgPeak), nameof(EditorHlgGamma), nameof(EditorOutputWhite), nameof(EditorOutputHlgPeak), nameof(EditorOutputHlgGamma), nameof(ShowOutputSdr), nameof(ShowOutputHlg), nameof(UseAutomaticToneMapping), nameof(ShowInputPq), nameof(ShowOutputPq),
                nameof(EditorInputPqPeak), nameof(EditorOutputPqPeak), nameof(EditorInputPeakSource), nameof(EditorOutputPeakSource), nameof(ToneExposure), nameof(ToneHighlightSaturation),
                nameof(EditorToneInputPeak), nameof(EditorToneOutputPeak), nameof(EditorClippingLuminance), nameof(EditorToneKnee), nameof(EditorToneExposure),
                nameof(EditorToneSaturation), nameof(ToneValidationStatus) })
            {
                OnPropertyChanged(name);
            }
        }
    }

    public enum ColorSpaceTransformToneMappingMode
    {
        [Display(Name = nameof(ColorSpaceTransformResources.MappingNone), ResourceType = typeof(ColorSpaceTransformResources), Order = 4)]
        None,

        [Display(Name = nameof(ColorSpaceTransformResources.ClipToOutputPeak), ResourceType = typeof(ColorSpaceTransformResources), Order = 0)]
        Clip,
        [Display(Name = "Möbius", Order = 1)]
        Mobius,
        [Display(Name = nameof(ColorSpaceTransformResources.Ymm4HlgToneMapping), ResourceType = typeof(ColorSpaceTransformResources), Order = 2)]
        Ymm4Hlg,
        [Display(Name = nameof(ColorSpaceTransformResources.Ymm4PqToneMapping), ResourceType = typeof(ColorSpaceTransformResources), Order = 3)]
        Ymm4Pq,
    }

    public enum ColorSpaceTransformGamutMappingMode
    {
        [Display(Name = nameof(ColorSpaceTransformResources.MappingNone), ResourceType = typeof(ColorSpaceTransformResources), Order = 2)]
        None,

        [Display(Name = nameof(ColorSpaceTransformResources.ClipToOutputGamut), ResourceType = typeof(ColorSpaceTransformResources), Order = 0)]
        Clip,

        [Display(Name = nameof(ColorSpaceTransformResources.GamutSoftCompression), ResourceType = typeof(ColorSpaceTransformResources), Order = 1)]
        LuminancePreservingSoftCompression,
    }
}
