using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter
{
    internal sealed class ToneMappingAdapter() : MappingAdapter<ToneMappingVideoEffect>("ToneMapping");
    internal sealed class GamutMappingAdapter() : MappingAdapter<GamutMappingVideoEffect>("GamutMapping");

    // YMM4 が選んだ独立エフェクトを、共通のマッピング処理器と配置通知へ接続する。
    internal abstract class MappingAdapter<T>(string name) : IColorManagedVideoEffectPlacementAdapter<T>
        where T : VideoEffectBase, IMappingVideoEffect
    {
        private readonly ColorSpaceTransformAdapter adapter = new();

        public string Name => name;
        public bool RequiresCompletedInputForFirstUpdate => adapter.RequiresCompletedInputForFirstUpdate;

        public IVideoEffectProcessor CreateVideoEffect(T effect, IGraphicsDevicesAndContext devices,
            IVideoEffectProcessor standard) => adapter.CreateVideoEffect(effect.Mapping, devices, standard);

        public IVideoEffectProcessor CreateVideoEffectWithContext(T effect, IGraphicsDevicesAndContext devices,
            IVideoEffectProcessor standard, bool commonTransformAvailable)
            => adapter.CreateVideoEffectWithContext(effect.Mapping, devices, standard, commonTransformAvailable);

        public void NotifyProjectColorContext(T effect, ProjectColorContext? context)
            => adapter.NotifyProjectColorContext(effect.Mapping, context);

        public bool MayChangeOutput(T effect, string propertyName)
            => adapter.MayChangeOutput(effect.Mapping, propertyName);

        public void NotifyPlacement(T effect, VideoEffectPlacementContext? placement)
            => adapter.NotifyPlacement(effect.Mapping, placement);
    }
}
