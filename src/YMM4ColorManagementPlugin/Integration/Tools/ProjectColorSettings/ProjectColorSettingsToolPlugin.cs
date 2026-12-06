// YMM4 のツールメニューにプロジェクト色設定を登録し、ビューと表示言語を対応付ける。
using System.Globalization;
using YMM4ColorManagementPlugin.Integration.Localization;
using YukkuriMovieMaker.Plugin;

namespace YMM4ColorManagementPlugin.Integration.Tools.ProjectColorSettings
{
    public sealed class ProjectColorSettingsToolPlugin : IToolPlugin, ILocalizePlugin
    {
        public string Name => IntegrationResources.ProjectColorSettingsToolName;
        public Type ViewModelType => typeof(ProjectColorSettingsViewModel);
        public Type ViewType => typeof(ProjectColorSettingsView);
        public bool AllowMultipleInstances => false;
        public void SetCulture(CultureInfo cultureInfo) => IntegrationResources.Culture = cultureInfo;
    }
}
