using YMM4ColorManagementPlugin.PluginApi.Color;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;
using YukkuriMovieMaker.Plugin;
using YukkuriMovieMaker.Plugin.Effects;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>色の意味を保持した更新を開始できないときに、標準処理への切替を拒否します。</summary>
    internal sealed class ColorManagedEffectUnavailableException(string reason) : NotSupportedException(reason);

    internal interface IColorManagedVideoEffectAdapter<TEffect> : IPlugin
        where TEffect : class, IVideoEffect
    {
        IVideoEffectProcessor CreateVideoEffect(TEffect effect, IGraphicsDevicesAndContext devices,
            IVideoEffectProcessor standard);

        /// <summary>標準処理器と、ホストの共通色変換が使えるかを渡します。</summary>
        IVideoEffectProcessor CreateVideoEffectWithContext(TEffect effect, IGraphicsDevicesAndContext devices,
            IVideoEffectProcessor standard, bool commonTransformAvailable)
            => CreateVideoEffect(effect, devices, standard);

        /// <summary>初回の Update に、途中の描画グラフより先に完成済みの入力面が必要かを返します。</summary>
        bool RequiresCompletedInputForFirstUpdate => false;

        void NotifyProjectColorContext(TEffect effect, ProjectColorContext? context)
        {
        }
    }
}
