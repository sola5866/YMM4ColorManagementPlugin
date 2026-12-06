// GPU 経路の公開完了を数え、複数の動画入力を含む累計を診断へ渡す。
namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts
{
    internal readonly record struct CanonicalPublicationMetricSnapshot(long GpuPublications);
    internal static class CanonicalPublicationMetrics
    {
        private static long gpuPublications;
        internal static CanonicalPublicationMetricSnapshot Capture() => new(Volatile.Read(ref gpuPublications));
        internal static void RecordGpuPublication() => Interlocked.Increment(ref gpuPublications);
    }
}
