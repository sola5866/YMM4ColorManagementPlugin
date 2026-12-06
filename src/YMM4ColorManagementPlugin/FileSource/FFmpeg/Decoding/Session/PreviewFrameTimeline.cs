using FFmpeg.AutoGen;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    // 復号ワーカーの観測を表示順で保持し、プレビューのフレーム選択に使う。
    // DecodedFrameTiming には FFmpeg が返した時刻と継続時間を保持する。
    internal sealed class PreviewFrameTimeline
    {
        private const int MinimumSamples = 6;
        private readonly double period;
        private readonly double nativeTick;
        private readonly DecodedFrameTiming[] samples = new DecodedFrameTiming[MinimumSamples];
        private int count, next;
        private long learnedQuantum;
        private double tolerance;

        internal PreviewFrameTimeline(AVRational nominal, AVRational average, AVRational timeBase)
        {
            if (nominal.num <= 0 || nominal.den <= 0 || average.num <= 0 || average.den <= 0
                || timeBase.num <= 0 || timeBase.den <= 0)
            {
                return;
            }

            var candidate = TimeSpan.TicksPerSecond * (double)nominal.den / nominal.num;
            var averagePeriod = TimeSpan.TicksPerSecond * (double)average.den / average.num;
            if (Math.Abs(candidate - averagePeriod) <= candidate / 1000)
            {
                period = candidate;
                nativeTick = TimeSpan.TicksPerSecond * (double)timeBase.num / timeBase.den;
            }
        }

        internal void Reset()
        {
            count = next = 0;
            learnedQuantum = 0;
            tolerance = 0;
        }

        internal void Observe(DecodedFrameTiming timing)
        {
            if (period <= 1 || !timing.IsValid || timing.TimelineTicks >= 1L << 53)
            {
                return;
            }

            if (count != 0)
            {
                var previous = samples[(next + samples.Length - 1) % samples.Length];
                if (timing.RawTimestamp <= previous.RawTimestamp
                    || GridIndex(timing) != GridIndex(previous) + 1)
                {
                    Reset();
                }
            }

            samples[next] = timing;
            next = (next + 1) % samples.Length;
            count = Math.Min(count + 1, samples.Length);
            if (count != samples.Length)
            {
                return;
            }

            var oldest = samples[next];
            var previousSample = oldest;
            long quantum = 0;
            var minimum = long.MaxValue;
            long maximum = 0;
            for (var i = 1; i < samples.Length; i++)
            {
                var sample = samples[(next + i) % samples.Length];
                var gap = checked(sample.RawTimestamp - previousSample.RawTimestamp);
                minimum = Math.Min(minimum, gap);
                maximum = Math.Max(maximum, gap);
                quantum = Gcd(quantum, gap);
                previousSample = sample;
            }

            var periodInNativeTicks = period / nativeTick;
            // 周期が正確な有理数の場合に必要な量子化誤差は、ネイティブ時刻の最大一刻み。
            // それ以外は、一周期を丸めた前後に相当する隣り合う二種類の刻み幅を要求する。
            // 刻みが粗い場合は個々のフレームを特定できない。
            if (minimum >= Math.Floor(periodInNativeTicks) && maximum <= Math.Ceiling(periodInNativeTicks))
            {
                quantum = 1;
            }
            else if (minimum == maximum && learnedQuantum > 0
                && (minimum == Math.Floor(periodInNativeTicks / learnedQuantum) * learnedQuantum
                    || minimum == Math.Ceiling(periodInNativeTicks / learnedQuantum) * learnedQuantum))
            {
                quantum = learnedQuantum;
            }
            else if (quantum == 0 || maximum - minimum != quantum
                     || quantum * nativeTick >= period / 4
                     || !(minimum < periodInNativeTicks && periodInNativeTicks < maximum))
            {
                learnedQuantum = 0;
                tolerance = 0;
                return;
            }

            var candidateTolerance = quantum * nativeTick / 2 + 1;
            foreach (var sample in samples)
            {
                if (Math.Abs(sample.TimelineTicks - GridStart(sample)) <= candidateTolerance)
                {
                    continue;
                }

                learnedQuantum = 0;
                tolerance = 0;
                return;
            }
            learnedQuantum = quantum;
            tolerance = candidateTolerance;
        }

        internal long GetStart(DecodedFrameTiming timing)
        {
            if (tolerance == 0)
            {
                return timing.TimelineTicks;
            }

            var grid = GridStart(timing);
            return Math.Abs(timing.TimelineTicks - grid) <= tolerance ? grid : timing.TimelineTicks;
        }

        internal bool Covers(DecodedFrameTiming previous, DecodedFrameTiming following, long target)
            => GetStart(previous) <= target && target < GetStart(following);

        private double GridIndex(DecodedFrameTiming timing) => Math.Round(timing.TimelineTicks / period);
        private long GridStart(DecodedFrameTiming timing) =>
            (long)Math.Round(GridIndex(timing) * period, MidpointRounding.AwayFromZero);

        private static long Gcd(long a, long b)
        {
            while (b != 0)
            {
                (a, b) = (b, a % b);
            }

            return a;
        }
    }
}
