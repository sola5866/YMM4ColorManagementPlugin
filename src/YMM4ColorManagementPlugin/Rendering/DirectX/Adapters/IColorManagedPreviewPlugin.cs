using YMM4ColorManagementPlugin.PluginApi.Preview;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>YMM4 のプラグインとして登録し、ホストが主プレビュー候補として選択できる表示です。</summary>
    internal interface IColorManagedPreviewPlugin : IPlugin, IColorManagedPreview
    {
    }
}
