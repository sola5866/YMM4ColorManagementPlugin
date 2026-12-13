using Vortice.Direct3D11;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Writers.ColorTransform.Direct3D11;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Integration
{
    public sealed partial class ColorManagementPlugin : IProjectOutputReader, IColorTextureTransforms
    {
        ColorResult<Func<ColorResult<ProjectOutputIntent>>> IProjectOutputReader.BindProjectOutput(
            IVideoFileWriterPlugin plugin, VideoInfo info)
        {
            Ymm4Connections.InternalHooks.FileWriter.NativeWriterConnection? writers = null;
            var status = lifecycle.GetConnectionStatus(product => (writers = product.Writers) is not null);
            return status == ColorStatus.Success
                ? writers!.BindProjectOutput(plugin, info)
                : ColorResult<Func<ColorResult<ProjectOutputIntent>>>.FromStatus(status);
        }

        IColorTextureTransform IColorTextureTransforms.Prepare(ID3D11Device device, int width, int height,
            ColorSpace input, ColorSpace output, ColorMapping mapping, double sdrWhiteNits, double targetPeakNits)
        {
            var product = lifecycle.RequireActiveFeatureHost(allowsAdmittedExport: true);
            if (product.Host.Api?.Transform is null)
            {
                throw new NotSupportedException("writer-project-output-transform-unavailable");
            }

            return BoundedOutputColorTransform.Prepare(device, width, height, input, output, mapping, sdrWhiteNits, targetPeakNits);
        }
    }
}
