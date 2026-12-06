using Newtonsoft.Json;
using System.IO;
using YMM4ColorManagementPlugin.ColorPipeline.Projects.Serialization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Plugin;
using YMM4ColorManagementPlugin.ColorPipeline.Projects;
using YMM4ColorManagementPlugin.Integration.Localization;

namespace YMM4ColorManagementPlugin.Integration.Settings
{
    /// <summary>新規プロジェクトのシーンに引き継ぐ設定を、YMM4 標準の設定機構で保存します。</summary>
    [JsonObject(MemberSerialization.OptIn)]
    public sealed class NewProjectColorSettings : SettingsBase<NewProjectColorSettings>
    {
        [JsonProperty]
        private string? NewProjectScene { get; set; }

        internal ProjectSceneColorSettings GetNewProjectScene(ProjectColorDefinitionSnapshot definitions)
        {
            if (NewProjectScene is { } json)
            {
                try
                {
                    return ProjectColorSettingsJson.ReadNewProjectSeed(json, definitions);
                }
                catch (Exception error) when (error is System.Text.Json.JsonException or InvalidDataException or ArgumentException
                    or FormatException or NotSupportedException or OverflowException)
                {
                    Log.Default.Write("Color Management: Invalid remembered scene settings.", error);
                }
            }

            return ProjectSceneColorSettings.Capture(new());
        }

        internal void RememberNewProjectScene(ProjectSceneColorSettings scene)
        {
            var json = ProjectColorSettingsJson.WriteNewProjectSeed(scene);
            if (NewProjectScene != json)
            {
                NewProjectScene = json;
                Save();
            }
        }

        public override SettingsCategory Category => SettingsCategory.None;
        public override string Name => IntegrationResources.PluginName;
        public override bool HasSettingView => false;
        public override object SettingView => throw new NotSupportedException("New project color settings have no settings view.");

        public override void Initialize()
        {
        }
    }
}
