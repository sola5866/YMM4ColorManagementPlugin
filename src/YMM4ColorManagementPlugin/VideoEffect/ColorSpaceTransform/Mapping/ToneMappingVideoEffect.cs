using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.ToneMapping;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform
{
    [VideoEffect(nameof(ColorSpaceTransformResources.ToneSection), [VideoEffectCategories.Filtering],
        ["HDR", "SDR", "RGB", "Tone"], true, false, ResourceType = typeof(ColorSpaceTransformResources))]
    public sealed class ToneMappingVideoEffect : VideoEffectBase, IMappingVideoEffect
    {
        private readonly ColorSpaceTransformVideoEffect mapping = new(preserveInputEncoding: true)
        {
            UseAutomaticInputColor = true,
            ToneMapping = ColorSpaceTransformToneMappingMode.Clip,
            RgbClipAutomatic = true
        };

        ColorSpaceTransformVideoEffect IMappingVideoEffect.Mapping => mapping;

        public ToneMappingVideoEffect()
            => mapping.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName ?? "");

        public override string Label => ColorSpaceTransformResources.ToneSection;

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ToneMappingName), ResourceType = typeof(ColorSpaceTransformResources), Order = 0)]
        [EnumComboBox(EnumComboBoxItemOrderRule.DisplayOrder, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [DefaultValue(ColorSpaceTransformToneMappingMode.Clip)]
        public ColorSpaceTransformToneMappingMode ToneMapping
        {
            get => mapping.ToneMapping;
            set => mapping.ToneMapping = value;
        }

        [JsonIgnore, Display(Name = nameof(ColorSpaceTransformResources.ToneAutomaticName), ResourceType = typeof(ColorSpaceTransformResources), Order = 1)]
        [ToggleSlider(PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneAutomatic), true)]
        public bool UseAutomaticToneMapping
        {
            get => mapping.UseAutomaticToneMapping;
            set => mapping.UseAutomaticToneMapping = value;
        }

        // RGB クリップと Möbius の自動設定は、方式を切り替えても個別に保持する。
        [JsonProperty, Browsable(false), DefaultValue(true)]
        public bool RgbClipAutomatic { get => mapping.RgbClipAutomatic; set => mapping.RgbClipAutomatic = value; }
        [JsonProperty, Browsable(false)]
        public bool MobiusAutomatic { get => mapping.MobiusAutomatic; set => mapping.MobiusAutomatic = value; }

        [JsonIgnore, Browsable(false)]
        public bool ShowToneAutomatic => mapping.ShowToneAutomatic;
        [JsonIgnore, Browsable(false)]
        public bool ShowToneClip => mapping.ShowToneClip;
        [JsonIgnore, Browsable(false)]
        public bool ShowToneMobius => mapping.ShowToneMobius;

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ClippingLuminanceName), ResourceType = typeof(ColorSpaceTransformResources), Order = 2)]
        [ToneParameter("F3", "nit", 0, 10000, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneClip), true)]
        [DefaultValue(100d)]
        public double ClippingLuminanceNits { get => mapping.ClippingLuminanceNits; set => mapping.ClippingLuminanceNits = value; }

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ToneScaleName), ResourceType = typeof(ColorSpaceTransformResources), Order = 3)]
        [ToneParameter("F2", "EV", -16, 16, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        public double ToneExposure { get => mapping.ToneExposure; set => mapping.ToneExposure = value; }

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ToneInputPeakName), ResourceType = typeof(ColorSpaceTransformResources), Order = 4)]
        [ToneParameter("F3", "nit", .001, 10000, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(1000d)]
        public double ToneInputPeakNits { get => mapping.ToneInputPeakNits; set => mapping.ToneInputPeakNits = value; }

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ToneOutputPeakName), ResourceType = typeof(ColorSpaceTransformResources), Order = 5)]
        [ToneParameter("F3", "nit", 0, 10000, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(100d)]
        public double ToneOutputPeakNits { get => mapping.ToneOutputPeakNits; set => mapping.ToneOutputPeakNits = value; }

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ToneKneeName), ResourceType = typeof(ColorSpaceTransformResources), Order = 6)]
        [ToneParameter("F3", "nit", 0, 10000, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(50d)]
        public double ToneKneeNits { get => mapping.ToneKneeNits; set => mapping.ToneKneeNits = value; }

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.ToneChannelMixName), ResourceType = typeof(ColorSpaceTransformResources), Order = 7)]
        [ToneParameter("F1", "%", 0, 100, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowToneMobius), true)]
        [DefaultValue(100d)]
        public double ToneHighlightSaturation { get => mapping.ToneHighlightSaturation; set => mapping.ToneHighlightSaturation = value; }

        [JsonIgnore, Browsable(false)]
        public double EditorClippingLuminance { get => mapping.EditorClippingLuminance; set => mapping.EditorClippingLuminance = value; }
        [JsonIgnore, Browsable(false)]
        public double EditorToneExposure { get => mapping.EditorToneExposure; set => mapping.EditorToneExposure = value; }
        [JsonIgnore, Browsable(false)]
        public double EditorToneInputPeak { get => mapping.EditorToneInputPeak; set => mapping.EditorToneInputPeak = value; }
        [JsonIgnore, Browsable(false)]
        public double EditorToneOutputPeak { get => mapping.EditorToneOutputPeak; set => mapping.EditorToneOutputPeak = value; }
        [JsonIgnore, Browsable(false)]
        public double EditorToneKnee { get => mapping.EditorToneKnee; set => mapping.EditorToneKnee = value; }
        [JsonIgnore, Browsable(false)]
        public double EditorToneSaturation { get => mapping.EditorToneSaturation; set => mapping.EditorToneSaturation = value; }

        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => mapping.CreateVideoEffect(devices);
        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
        protected override IEnumerable<IAnimatable> GetAnimatables() => [];
    }
}
