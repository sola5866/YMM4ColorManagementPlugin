// 設定ツールは選択中のプロジェクトをこの編集窓口から読み書きする。
using YMM4ColorManagementPlugin.ColorPipeline.Projects;

namespace YMM4ColorManagementPlugin.Integration.Tools.ProjectColorSettings
{
    internal interface IProjectColorSettingsEditContext
    {
        YMM4ColorManagementPlugin.ColorPipeline.Projects.ProjectColorSettings Draft
        {
            get;
        }
        ProjectTimelineColorSettings TimelineDraft
        {
            get;
        }
        ProjectColorDefinitionSnapshot Definitions
        {
            get;
        }
        bool IsCurrent
        {
            get;
        }
        bool HasChanges
        {
            get;
        }
        bool Apply();
    }
}
