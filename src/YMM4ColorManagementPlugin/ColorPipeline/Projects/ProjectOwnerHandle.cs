using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Projects
{
    /// <summary>ストアが発行したプロジェクトの所有権です。識別子だけでは関連付けや終了を許可しません。</summary>
    internal sealed class ProjectOwnerHandle(ProjectColorPolicyStore store, HostObjectId project)
    {
        internal ProjectColorPolicyStore Store { get; } = store;
        internal HostObjectId Project { get; } = project;
    }
}
