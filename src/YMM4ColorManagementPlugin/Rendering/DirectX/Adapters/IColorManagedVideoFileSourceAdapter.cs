using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>YMM4 が選択した入力プラグインのために、ホストの生成スコープで使う動画ソースを提供します。</summary>
    internal interface IColorManagedVideoFileSourceAdapter<TPlugin> : IPlugin
        where TPlugin : class, IVideoFileSourcePlugin
    {
        IVideoFileSource? CreateVideoFileSource(TPlugin plugin, IGraphicsDevicesAndContext devices,
            string filePath, VideoFileSourceCreationContext creation);
    }
}
