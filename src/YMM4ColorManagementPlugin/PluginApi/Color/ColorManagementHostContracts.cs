using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>カラーマネジメントホストが提供するフレームと機能の入口です。役割に対応する任意機能は null を返す場合があります。</summary>
    internal interface IColorManagementHost
    {
        HostDescriptor Descriptor
        {
            get;
        }
        IPreviewHost? Preview
        {
            get;
        }
        ITransformHost? Transform
        {
            get;
        }
        internal IManagedEffectHost? Effects => null;
        ICompositeFrameProvider Frames
        {
            get;
        }
        IItemSourceColorStatusHost SourceStatus
        {
            get;
        }
        IItemSourceColorRefreshHost SourceRefresh
        {
            get;
        }
    }
}
