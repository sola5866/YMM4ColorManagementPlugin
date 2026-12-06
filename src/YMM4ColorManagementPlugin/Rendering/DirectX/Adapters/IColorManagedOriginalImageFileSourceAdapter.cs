using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.FileSource;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>YMM4 が選んだ画像入力の一回分の復号を引き受けます。ホストは同じ原画から標準画像も作ります。
    /// 未対応のファイルは null を返すと、通常の CreateBitmap に戻ります。</summary>
    internal interface IColorManagedOriginalImageFileSourceAdapter<TPlugin> : IPlugin where TPlugin : class, IImageFileSourcePlugin
    {
        IOriginalImageLease? AcquireOriginal(TPlugin plugin, OriginalImageReadRequest request);
    }
}
