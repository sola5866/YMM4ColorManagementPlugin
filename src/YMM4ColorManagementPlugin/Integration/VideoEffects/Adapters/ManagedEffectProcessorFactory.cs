using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Registration;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters
{
    internal static class ManagedEffectProcessorFactory
    {
        internal static OrdinaryEffectProcessorAdapter Create(ParticipantRegistry registry, HostObjectIdentityMap identities,
            IVideoEffect effect, IGraphicsDevicesAndContext graphics, IColorVideoEffectProcessor processor,
            Func<OrdinaryProcessorBinding, ID2D1Image, EffectDescription, Func<ID2D1Image, EffectDescription, NativeEffectUpdateResult>, OrdinaryEffectProcessorAdapter, NativeEffectUpdateResult> dispatch,
            Action requireCurrent, Func<IColorVideoEffectProcessor, ID2D1Image, ColorEffectContext> getColorContext)
        {
            PluginApiContract.RequireCompatibleAssembly(processor.GetType());
            return OrdinaryEffectProcessorFactory.Create(registry, identities, effect, graphics, processor, dispatch, requireCurrent, getColorContext);
        }
    }
}
