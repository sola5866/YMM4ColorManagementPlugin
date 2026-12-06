namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    // 復号ワーカーが先へ進む一回の試行を計測する。フレーム、ネイティブハンドル、ホストへの公開権限は保持しない。
    internal sealed class PreviewForwardDecodeBudget(int packets = 256, int receives = 512, int frames = 128)
    {
        internal const long MaximumGapTicks = TimeSpan.TicksPerSecond;
        internal int Packets
        {
            get; private set;
        }
        internal int Receives
        {
            get; private set;
        }
        internal int Frames
        {
            get; private set;
        }
        internal bool HasFrameCapacity => Frames < frames;
        internal bool TakePacket()
        {
            if (Packets >= packets)
            {
                return false;
            }

            Packets++;
            return true;
        }
        internal bool TakeReceive()
        {
            if (Receives >= receives)
            {
                return false;
            }

            Receives++;
            return true;
        }
        internal bool TakeFrame()
        {
            if (Frames >= frames)
            {
                return false;
            }

            Frames++;
            return true;
        }
    }
}
