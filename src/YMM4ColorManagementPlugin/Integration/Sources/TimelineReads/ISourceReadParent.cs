using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal interface ISourceReadParent
    {
        HostObjectId Root
        {
            get;
        }
        HostObjectId Source
        {
            get;
        }
        bool CanReadScene
        {
            get;
        }
        void RequireCurrent();
    }
}
