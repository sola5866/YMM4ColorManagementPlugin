using System.Globalization;
using YukkuriMovieMaker.Plugin;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Connection
{
    // エフェクトが生成される前に、YMM4 の起動時の通知で接続を確定します。
    public sealed class CstStartupPlugin : ILocalizePlugin
    {
        public string Name => ColorSpaceTransformResources.ColorSpaceTransformEffectName;

        public void SetCulture(CultureInfo cultureInfo)
        {
            ArgumentNullException.ThrowIfNull(cultureInfo);
            ColorSpaceTransformVideoEffect.PrepareConnection();
        }
    }
}
