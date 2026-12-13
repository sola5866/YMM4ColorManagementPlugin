using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution.Routing
{
    // 入力セッションのロック下で要求履歴を更新し、新しい先読みの開始可否を決める。
    // 発行済みのコピーと準備済みフレームの採用は、それぞれの既存の条件で扱う。
    internal sealed class PreviewDecodeDemand
    {
        private string? key;
        private bool gpu, suppressed;
        private long? previous;
        private long adoptions;
        private int slow, fast;

        internal bool Observe(long ticks, string? cursorKey, bool preferGpu, long adoptionCount)
        {
            if (previous is null || key != cursorKey || gpu != preferGpu || ticks < previous)
            {
                Reset();
                key = cursorKey;
                gpu = preferGpu;
                previous = ticks;
                adoptions = adoptionCount;
                return true;
            }
            if (ticks == previous)
            {
                return !suppressed;
            }

            var gap = ticks - previous.Value;
            if (gap > DecodedFramePrefetchBuffer.HorizonTicks && adoptionCount == adoptions)
            {
                fast = 0;
                slow = Math.Min(3, slow + 1);
                if (slow == 3)
                {
                    suppressed = true;
                }
            }
            else
            {
                slow = 0;
                fast = Math.Min(3, fast + 1);
                if (fast == 3)
                {
                    suppressed = false;
                }
            }
            previous = ticks;
            adoptions = adoptionCount;
            return !suppressed;
        }
        internal void Reset()
        {
            key = null;
            previous = null;
            slow = fast = 0;
            suppressed = false;
            adoptions = 0;
        }
    }
}
