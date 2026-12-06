using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Exo;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Player.Video.Effects;
using YukkuriMovieMaker.Plugin.Effects;
using Newtonsoft.Json;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform
{
    [VideoEffect(nameof(ColorSpaceTransformResources.GamutSection), [VideoEffectCategories.Filtering],
        ["HDR", "SDR", "RGB", "Gamut"], true, false, ResourceType = typeof(ColorSpaceTransformResources))]
    public sealed class GamutMappingVideoEffect : VideoEffectBase, IMappingVideoEffect
    {
        private readonly ColorSpaceTransformVideoEffect mapping = new(preserveInputEncoding: true)
        {
            UseAutomaticInputColor = true,
            GamutMapping = ColorSpaceTransformGamutMappingMode.Clip
        };

        ColorSpaceTransformVideoEffect IMappingVideoEffect.Mapping => mapping;

        public GamutMappingVideoEffect()
            => mapping.PropertyChanged += (_, e) => OnPropertyChanged(e.PropertyName ?? "");

        public override string Label => ColorSpaceTransformResources.GamutSection;

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.GamutMappingName), ResourceType = typeof(ColorSpaceTransformResources), Order = 0)]
        [EnumComboBox(EnumComboBoxItemOrderRule.DisplayOrder, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [DefaultValue(ColorSpaceTransformGamutMappingMode.Clip)]
        public ColorSpaceTransformGamutMappingMode GamutMapping
        {
            get => mapping.GamutMapping;
            set => mapping.GamutMapping = value;
        }

        [JsonIgnore, Browsable(false)]
        public bool ShowGamutCompression => mapping.ShowGamutCompression;

        [JsonProperty, Display(Name = nameof(ColorSpaceTransformResources.GamutCompressionStartName), ResourceType = typeof(ColorSpaceTransformResources), Order = 1)]
        [TextBoxSlider("F1", "%", 0, 99, PropertyEditorSize = PropertyEditorSize.FullWidth)]
        [ShowPropertyEditorWhen(nameof(ShowGamutCompression), true)]
        [DefaultValue(80d)]
        public double GamutCompressionStartPercent
        {
            get => mapping.GamutCompressionStartPercent;
            set => mapping.GamutCompressionStartPercent = value;
        }

        public override IVideoEffectProcessor CreateVideoEffect(IGraphicsDevicesAndContext devices) => mapping.CreateVideoEffect(devices);
        public override IEnumerable<string> CreateExoVideoFilters(int keyFrameIndex, ExoOutputDescription exoOutputDescription) => [];
        protected override IEnumerable<IAnimatable> GetAnimatables() => [];
    }
}
