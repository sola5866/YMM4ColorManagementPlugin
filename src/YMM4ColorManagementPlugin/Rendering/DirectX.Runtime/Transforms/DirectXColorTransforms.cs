using SharpGen.Runtime;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal sealed class DirectXColorTransforms(ColorGraphicsSession session, ID2D1DeviceContext context) : IColorTransforms
    {
        public ColorResult<IColorTransformNode> CreateGraphTransform()
            => Create(session, context, requireTransformFeature: true);

        internal static ColorResult<IColorTransformNode> Create(ColorGraphicsSession session, ID2D1DeviceContext context,
            bool requireTransformFeature)
        {
            var status = session.CheckGraphTransformAccess(allowThreadMovement: false, requireTransformFeature);
            if (status != ColorStatus.Success)
            {
                return ColorResult<IColorTransformNode>.FromStatus(status);
            }

            try
            {
                return ColorResult<IColorTransformNode>.Ok(new DirectXColorTransformNode(session, context, requireTransformFeature));
            }
            catch (SharpGenException error)
            {
                return ColorResult<IColorTransformNode>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
            }
        }
    }
}
