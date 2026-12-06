using System.Globalization;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Localization;
using YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.PlayerDraw;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Preview
{
    /// <summary>YMM4 のプレビューを登録し、単体の標準補正と中核のカラーマネジメント表示に接続します。</summary>
    public sealed class ColorManagementPreviewPlugin : IPlugin, ILocalizePlugin, IDisposable
    {
        private readonly PreviewPlayerDrawHooks hooks = new();

        public string Name => ColorManagedPreviewResources.PluginName;
        public void SetCulture(CultureInfo cultureInfo)
        {
            ColorManagedPreviewResources.Culture = cultureInfo ?? throw new ArgumentNullException(nameof(cultureInfo));
            hooks.PrepareDisplay();
        }

        public void Dispose() => hooks.Dispose();
    }
}
