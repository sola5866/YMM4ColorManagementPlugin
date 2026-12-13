// FFmpegのネイティブ資源の所有数を追跡する。
namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Runtime
{
    internal static class FfmpegNativeOwnership
    {
        private static int formats;
        private static int decoders;
        private static int packets;
        private static int frames;
        private static int workers;

        internal static int Formats => Volatile.Read(ref formats);
        internal static int Decoders => Volatile.Read(ref decoders);
        internal static int Packets => Volatile.Read(ref packets);
        internal static int Frames => Volatile.Read(ref frames);
        internal static int Workers => Volatile.Read(ref workers);

        internal static void FormatAcquired() => Interlocked.Increment(ref formats);
        internal static void FormatReleased() => Interlocked.Decrement(ref formats);
        internal static void DecoderAcquired() => Interlocked.Increment(ref decoders);
        internal static void DecoderReleased() => Interlocked.Decrement(ref decoders);
        internal static void PacketAcquired() => Interlocked.Increment(ref packets);
        internal static void PacketReleased() => Interlocked.Decrement(ref packets);
        internal static void FrameAcquired() => Interlocked.Increment(ref frames);
        internal static void FrameReleased() => Interlocked.Decrement(ref frames);
        internal static void WorkerStarted() => Interlocked.Increment(ref workers);
        internal static void WorkerStopped() => Interlocked.Decrement(ref workers);
    }
}
