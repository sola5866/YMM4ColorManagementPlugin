// 日本語を地域指定なしで受け取った場合は、同梱の ja-JP リソースを使う。
using System.Globalization;
using System.Resources;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Localization
{
    internal static class FileSourceResources
    {
        private static readonly ResourceManager Manager = new("YMM4ColorManagementPlugin.FileSource.FFmpeg.Localization.FileSourceResources", typeof(FileSourceResources).Assembly);
        internal static CultureInfo? Culture
        {
            get; set;
        }
        internal static string PluginName
        {
            get
            {
                var culture = Culture ?? CultureInfo.CurrentUICulture;
                if (culture.Name == "ja")
                {
                    culture = CultureInfo.GetCultureInfo("ja-JP");
                }

                return Manager.GetString(nameof(PluginName), culture) ?? throw new MissingManifestResourceException(nameof(PluginName));
            }
        }
    }
}
