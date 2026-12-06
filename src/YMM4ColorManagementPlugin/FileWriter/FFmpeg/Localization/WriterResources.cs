using System.Globalization;
using System.Resources;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Localization
{
    /// <summary>Writer 画面の文言を管理します。診断 ID と保存用トークンは各呼び出し側が管理します。</summary>
    internal static class WriterResources
    {
        private static readonly ResourceManager Manager = new(
            "YMM4ColorManagementPlugin.FileWriter.FFmpeg.Localization.WriterResources", typeof(WriterResources).Assembly);

        internal static CultureInfo? Culture
        {
            get; set;
        }

        internal static string Get(string key, CultureInfo? culture = null, params object[] arguments)
        {
            culture ??= Culture ?? CultureInfo.CurrentUICulture;
            // 中立カルチャ ja も ja-JP に寄せて、エディターで選ばれた日本語の表示を保つ。
            if (culture.TwoLetterISOLanguageName == "ja")
            {
                culture = CultureInfo.GetCultureInfo("ja-JP");
            }

            var text = Manager.GetString(key, culture) ?? throw new MissingManifestResourceException("Missing Writer UI resource: " + key);
            return arguments.Length == 0 ? text : string.Format(CultureInfo.CurrentCulture, text, arguments);
        }
    }
}
