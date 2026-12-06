using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.Integration.Ymm4Connections.Features;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Connection
{
    internal static class CstProcessorConnection
    {
        internal static IVideoEffectProcessor Create(ColorSpaceTransformVideoEffect effect, IGraphicsDevicesAndContext devices)
        {
            ArgumentNullException.ThrowIfNull(devices);
            var standard = new ColorSpaceTransformStandardProcessor(effect, devices);
            try
            {
                var feature = managedConnection.Current;
                if (feature.Status is "pending" or "blocked")
                {
                    throw new InvalidOperationException(feature.Reason ?? "Color management effect processing is not available yet.");
                }

                if (feature.Status != "ready")
                {
                    standard.ActivateStandard();
                }

                return standard;
            }
            catch
            {
                standard.Dispose();
                throw;
            }
        }

        private static readonly OptionalColorManagementFeature<
            Func<IVideoEffect, IGraphicsDevicesAndContext, IVideoEffectProcessor, IVideoEffectProcessor?>> managedConnection =
            new("video-effect", 1, "ymm4");

        internal static void PrepareConnection() => managedConnection.Prepare();

        internal static bool AssumeManagedEditorForTests
        {
            get; set;
        }

        internal static void InitializeEditorAvailability(ColorSpaceTransformVideoEffect effect)
        {
            if (effect.HasCstStandardObservation() || AssumeManagedEditorForTests)
            {
                return;
            }

            var feature = managedConnection.Current;
            if (feature.Status is "unavailable" or "unsupported")
            {
                effect.ActivateStandardObservation();
            }
        }

    }
}
