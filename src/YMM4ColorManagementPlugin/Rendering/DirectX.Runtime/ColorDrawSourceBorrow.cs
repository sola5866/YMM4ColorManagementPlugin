using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    internal abstract class ColorDrawSourceBorrow : IDisposable
    {
        internal abstract ColorGraphView View { get; }
        internal abstract ColorFrameInfo Header { get; }
        internal abstract ColorTimelineInfo? Timeline { get; }
        internal abstract void RecordDrawCompletion(ExecutionContextStamp completedQueue);
        public abstract void Dispose();
    }
}
