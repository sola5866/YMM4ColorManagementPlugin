using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>標準画素を使う読み取りでも、ホストの予算と終了処理を共有できる任意の契約です。</summary>
    internal interface IColorManagedStandardVideoFileSourceAdapter<TPlugin> : IColorManagedVideoFileSourceAdapter<TPlugin>
        where TPlugin : class, IVideoFileSourcePlugin
    {
        /// <summary>未対応なら null、受理した場合はソースと Dispose 後の GPU 完了を返します。</summary>
        (IVideoFileSource Source, Task Completion)? CreateStandardVideoFileSource(TPlugin plugin,
            IGraphicsDevicesAndContext devices, string filePath, VideoFileSourceCreationContext creation);
    }
}