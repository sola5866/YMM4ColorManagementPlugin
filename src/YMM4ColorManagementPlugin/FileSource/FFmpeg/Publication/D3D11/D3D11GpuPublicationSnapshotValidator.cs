// GPU公開前のデバイスと資源の状態が有効か確認する。
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    internal sealed class D3D11GpuPublicationSnapshotValidator(long adapterLuid, long deviceGeneration)
    {
        private readonly object gate = new();
        private long lastFrameSequence;

        internal bool TryAccept(CanonicalNativeResourceSnapshot snapshot, out string reason, bool hasConsumerWait = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            lock (gate)
            {
                var ordered = snapshot.Synchronization is CanonicalNativeSynchronization.SharedSurfaceConsumerOrdered
                    or CanonicalNativeSynchronization.SameDeviceConsumerOrdered;
                reason = snapshot switch
                {
                    { AdapterLuid: var value } when value != adapterLuid => "adapter-luid-mismatch",
                    { DeviceGeneration: var value } when value != deviceGeneration => "device-generation-stale",
                    { ResourceGeneration: <= 0 } => "resource-generation-invalid",
                    { Subresource: not 0 } => "subresource-unsupported",
                    { ProducerCompleted: false } when !hasConsumerWait || !ordered
                        => "producer-incomplete",
                    { PublicationDevice: 0 } when ordered => "consumer-device-missing",
                    { PublicationQueue: 0 } when ordered => "consumer-queue-missing",
                    { FrameSequence: <= 0 } => "frame-sequence-invalid",
                    { FrameSequence: var value } when value <= lastFrameSequence => "frame-sequence-duplicate-or-stale",
                    _ => string.Empty,
                };
                if (reason.Length != 0)
                {
                    return false;
                }

                lastFrameSequence = snapshot.FrameSequence;
                return true;
            }
        }
    }
}
