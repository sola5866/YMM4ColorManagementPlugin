using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter
{
    /// <summary>YMM4が選んだCSTの標準処理器を受け取り、カラーマネジメントの更新に接続します。</summary>
    internal sealed class ColorSpaceTransformAdapter :
        IColorManagedVideoEffectPlacementAdapter<ColorSpaceTransformVideoEffect>
    {
        private readonly ColorSpaceTransformFeature feature = new();

        public string Name => "CST";
        public bool RequiresCompletedInputForFirstUpdate => feature.RequiresCompletedInputForFirstUpdate;

        public IVideoEffectProcessor CreateVideoEffect(ColorSpaceTransformVideoEffect effect,
            IGraphicsDevicesAndContext devices, IVideoEffectProcessor standard)
        {
            throw new ColorManagedEffectUnavailableException("cst-fp32-shared-transform-unavailable");
        }

        public IVideoEffectProcessor CreateVideoEffectWithContext(ColorSpaceTransformVideoEffect effect,
            IGraphicsDevicesAndContext devices, IVideoEffectProcessor standard, bool commonTransformAvailable)
            => commonTransformAvailable
                ? feature.CreateVideoEffect(effect, devices, standard)
                : throw new ColorManagedEffectUnavailableException("cst-fp32-shared-transform-unavailable");

        public void NotifyProjectColorContext(ColorSpaceTransformVideoEffect effect, ProjectColorContext? context)
            => feature.NotifyProjectColorContext(effect, context);

        public bool MayChangeOutput(ColorSpaceTransformVideoEffect effect, string propertyName)
            => feature.MayChangeOutput(propertyName);

        public void NotifyPlacement(ColorSpaceTransformVideoEffect effect, VideoEffectPlacementContext? placement)
            => feature.NotifyPlacement(effect, placement);
    }
}
