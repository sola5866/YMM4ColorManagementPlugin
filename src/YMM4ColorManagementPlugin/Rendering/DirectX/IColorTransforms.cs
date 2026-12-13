using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    public interface IColorTransforms
    {
        ColorResult<IColorTransformNode> CreateGraphTransform();
    }
}
