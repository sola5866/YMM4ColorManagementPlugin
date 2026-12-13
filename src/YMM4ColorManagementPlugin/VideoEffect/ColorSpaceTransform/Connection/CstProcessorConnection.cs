using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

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
                var status = ColorManagement.TryGetHost().Status;
                if (status is ColorStatus.Unavailable or ColorStatus.Unsupported)
                {
                    standard.ActivateStandard();
                }
                else if (status != ColorStatus.Success)
                {
                    throw new InvalidOperationException($"Color management effect processing is not available ({status}).");
                }

                return new ColorSpaceTransformVideoEffectProcessor(CstManagedState.For(effect), devices, standard,
                    managed: status == ColorStatus.Success);
            }
            catch
            {
                standard.Dispose();
                throw;
            }
        }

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

            if (ColorManagement.TryGetHost().Status is ColorStatus.Unavailable or ColorStatus.Unsupported)
            {
                effect.ActivateStandardObservation();
            }
        }

    }
}
