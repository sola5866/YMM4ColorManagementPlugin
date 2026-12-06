// モニター、ソース、ターゲット、トポロジーから、観測した表示先の世代を識別する。
namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    internal sealed record PreviewDisplayTargetIdentity(
        IntPtr Monitor,
        string DisplayDeviceName,
        long SourceAdapterLuid,
        uint SourceId,
        long TargetAdapterLuid,
        uint TargetId,
        string MonitorDevicePath,
        string TopologyKey)
    {
        public string GenerationKey => string.Join("|", Monitor, DisplayDeviceName,
            SourceAdapterLuid, SourceId, TargetAdapterLuid, TargetId, MonitorDevicePath, TopologyKey);
    }
}
