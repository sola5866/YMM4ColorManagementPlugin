using System.Windows;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileWriter;
using YukkuriMovieMaker.Project;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>YMM4 が選択した Writer のために、ホストに接続する書き出し処理を提供します。</summary>
    internal interface IColorManagedVideoFileWriterAdapter<TPlugin> : IPlugin
        where TPlugin : class, IVideoFileWriterPlugin
    {
        /// <summary>ホストが完了・中止まで書き出し進捗を転送するかを指定します。</summary>
        bool UseHostProgress => true;

        IVideoFileWriter CreateVideoFileWriter(TPlugin plugin, string path, VideoInfo videoInfo);

        /// <summary>書き出しの設定画面を返します。null の場合、このアダプターは設定画面を追加しません。</summary>
        UIElement? GetVideoConfigView(TPlugin plugin, string projectName, VideoInfo videoInfo,
            int length, VideoFileWriterSettingsContext context) => null;
    }
}
