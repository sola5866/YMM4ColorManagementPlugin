using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Frames
{
    /// <summary>ネイティブ動画面の予算。GPUの完了と面の所有権は、予約したソースが管理します。</summary>
    internal sealed class VideoSourceGpuMemoryReservation : IDisposable
    {
        private readonly object gate = new();
        private IResourceMemoryAllocation? claim;

        internal VideoSourceGpuMemoryReservation(IResourceMemoryAllocation claim) => this.claim = claim;

        public void Commit()
        {
            lock (gate)
            {
                (claim ?? throw new ObjectDisposedException(nameof(VideoSourceGpuMemoryReservation))).Commit();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                claim?.Dispose();
                claim = null;
            }
        }
    }
}