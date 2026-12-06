// GPU公開資源の退役イベントを診断用に通知する。
using System.Diagnostics.Tracing;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Gpu.D3D11
{
    [EventSource(Name = "YMM4ColorManagementPlugin-VideoInput-Ffmpeg-GpuRetirement")]
    internal sealed class D3D11GpuRetirementEventSource : EventSource
    {
        internal static readonly D3D11GpuRetirementEventSource Log = new();

        private D3D11GpuRetirementEventSource()
        {
        }

        [Event(1, Level = EventLevel.Informational)]
        internal void ProducerCompleted(long frameSequence, long resourceIdentity, long deviceGeneration, long resourceGeneration) =>
            WriteIfEnabled(1, frameSequence, resourceIdentity, deviceGeneration, resourceGeneration);

        [Event(2, Level = EventLevel.Informational)]
        internal void LocalGraphDisconnected(long frameSequence, long resourceIdentity, long deviceGeneration, long resourceGeneration) =>
            WriteIfEnabled(2, frameSequence, resourceIdentity, deviceGeneration, resourceGeneration);

        [Event(3, Level = EventLevel.Informational)]
        internal void HostLeaseReturned(long frameSequence, long resourceIdentity, long deviceGeneration, long resourceGeneration) =>
            WriteIfEnabled(3, frameSequence, resourceIdentity, deviceGeneration, resourceGeneration);

        [Event(4, Level = EventLevel.Informational)]
        internal void SlotAvailable(long frameSequence, long resourceIdentity, long deviceGeneration, long resourceGeneration) =>
            WriteIfEnabled(4, frameSequence, resourceIdentity, deviceGeneration, resourceGeneration);

        [NonEvent]
        private void WriteIfEnabled(
            int eventId,
            long frameSequence,
            long resourceIdentity,
            long deviceGeneration,
            long resourceGeneration)
        {
            if (IsEnabled())
            {
                WriteEvent(eventId, frameSequence, resourceIdentity, deviceGeneration, resourceGeneration);
            }
        }
    }
}
