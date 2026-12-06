using YMM4ColorManagementPlugin.PluginApi;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    public enum ColorFeature
    {
        Frames,
        Transforms,
    }

    /// <summary>YMM4 のプラグイン一覧からカラーマネジメントホストを取得します。</summary>
    public static class ColorManagement
    {
        public static ColorResult<IColorManagementHost> TryGetHost()
        {
            if (PluginLoader.Plugins is not { } plugins)
            {
                return ColorResult<IColorManagementHost>.FromStatus(ColorStatus.NotReady);
            }

            IColorManagementHost? selected = null;
            foreach (var plugin in plugins)
            {
                if (plugin is not IColorManagementHost host || ReferenceEquals(selected, host))
                {
                    continue;
                }

                if (selected is not null)
                {
                    return ColorResult<IColorManagementHost>.FromStatus(ColorStatus.AmbiguousHost);
                }

                selected = host;
            }

            if (selected is null)
            {
                return ColorResult<IColorManagementHost>.FromStatus(ColorStatus.Unavailable);
            }

            var status = selected.ConnectionStatus;
            return status == ColorStatus.Success
                ? ColorResult<IColorManagementHost>.Ok(selected)
                : ColorResult<IColorManagementHost>.FromStatus(status);
        }
    }

    /// <summary>型付きのカラーマネジメントホストです。機能の利用可否は終了開始や設定により変わります。</summary>
    public interface IColorManagementHost
    {
        ColorStatus ConnectionStatus { get; }

        ColorResult<IColorGraphicsSession> TryBind(IGraphicsDevicesAndContext devices);

        ColorStatus GetFeatureStatus(ColorFeature feature);
    }
}
