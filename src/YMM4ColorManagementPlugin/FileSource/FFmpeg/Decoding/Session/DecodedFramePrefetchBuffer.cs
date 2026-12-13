using YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Contracts;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Decoding.Session
{
    // 復号ワーカーがこのキューから取り出す。容量調整では、別スレッドが準備済み項目を除く場合がある。
    // ネイティブ資源の返却は、必ずキューのロックを解いてから行う。
    // 各項目はコピーとメモリ予約を保持する。発行済みのプレビューコピーは GPU が使い終えるまで AVFrame も保持する。
    // 先読みの結果はホストへの公開権限を持たない。
    internal sealed class DecodedFramePrefetchBuffer : IDisposable
    {
        internal const int FrameLimit = 4;
        internal const long HorizonTicks = TimeSpan.TicksPerSecond / 15;
        private readonly Queue<Entry> ready = new();
        private readonly object gate = new();
        private string? cursorKey;
        internal int Count
        {
            get
            {
                lock (gate)
                {
                    return ready.Count;
                }
            }
        }
        internal string? CursorKey
        {
            get
            {
                lock (gate)
                {
                    return cursorKey;
                }
            }
        }
        internal long EndTicks
        {
            get
            {
                lock (gate)
                {
                    return ready.Count == 0 ? 0 : ready.Last().Selection.Timing.EndTicks;
                }
            }
        }

        internal void Begin(string key)
        {
            Entry[] removed;
            lock (gate)
            {
                if (cursorKey == key)
                {
                    return;
                }

                removed = Drain();
                cursorKey = key;
            }
            Return(removed);
        }

        // キューが満杯の場合も含め、二つの引数の所有権を受け取る。
        internal bool Add(DecodedFrameSelection selection, IDisposable reservation, bool allowQueuedCopy = false)
        {
            var entry = new Entry(selection, reservation);
            lock (gate)
            {
                if (ready.Count < FrameLimit && selection.Timing.IsValid
                    && selection.GpuInput is { } input && (allowQueuedCopy || input is not IQueuedDecodedGpuInput)
                    && (ready.Count == 0 || selection.Timing.TimelineTicks > ready.Last().Selection.Timing.TimelineTicks))
                {
                    ready.Enqueue(entry);
                    return true;
                }
            }
            entry.Dispose();
            return false;
        }

        internal Entry? Take(long ticks, string? key)
        {
            var removed = new List<Entry>();
            Entry? selected = null;
            lock (gate)
            {
                if (key != cursorKey)
                {
                    removed.AddRange(Drain());
                    cursorKey = null;
                }
                else
                {
                    while (ready.TryPeek(out var frame))
                    {
                        var interval = frame.Selection.Timing;
                        if (ticks < interval.TimelineTicks)
                        {
                            break;
                        }

                        if (ticks < interval.EndTicks)
                        {
                            selected = ready.Dequeue();
                            break;
                        }
                        removed.Add(ready.Dequeue());
                    }
                }
            }
            try
            {
                Return(removed);
            }
            catch { selected?.Dispose(); throw; }
            return selected;
        }

        internal Entry? TakeExact(DecodedFrameTiming timing, int presentationIndex, string key)
        {
            Entry? stale = null;
            lock (gate)
            {
                if (key != cursorKey || !ready.TryPeek(out var entry))
                {
                    return null;
                }

                // プレビュー側が準備するのは一枚だけ。まだ選択されていない先のコピーは次の要求に残す。
                var frame = entry.Selection;
                if (frame.Timing == timing && frame.PresentationIndex == presentationIndex)
                {
                    return ready.Dequeue();
                }

                if (frame.Timing.TimelineTicks < timing.TimelineTicks
                    || frame.Timing.TimelineTicks == timing.TimelineTicks && frame.PresentationIndex <= presentationIndex)
                {
                    stale = ready.Dequeue();
                }
            }
            stale?.Dispose();
            return null;
        }

        public void Dispose()
        {
            Entry[] removed;
            lock (gate)
            {
                removed = Drain();
                cursorKey = null;
            }
            Return(removed);
        }
        private Entry[] Drain()
        {
            var entries = ready.ToArray();
            ready.Clear();
            return entries;
        }
        private static void Return(IEnumerable<Entry> entries)
        {
            List<Exception>? errors = null;
            foreach (var entry in entries)
            {
                try
                {
                    entry.Dispose();
                }
                catch (Exception error) { (errors ??= []).Add(error); }
            }

            if (errors is not null)
            {
                throw new AggregateException("Prefetch storage return failed.", errors);
            }
        }

        internal sealed class Entry(DecodedFrameSelection selection, IDisposable reservation) : IDisposable
        {
            private DecodedFrameSelection? selection = selection;
            private IDisposable? reservation = reservation;
            internal DecodedFrameSelection Selection => selection ?? throw new ObjectDisposedException(nameof(Entry));

            internal DecodedFrameSelection Transfer(CancellationToken token, CancellationToken creationCancellation = default, CancellationToken decoderShutdown = default)
            {
                var frame = selection ?? throw new ObjectDisposedException(nameof(Entry));
                var memory = reservation!;
                selection = null;
                reservation = null;
                return Gpu.D3D11.FfmpegPrefetchedGpuInput.Adopt(frame, token, memory, creationCancellation, decoderShutdown);
            }

            public void Dispose()
            {
                try
                {
                    Interlocked.Exchange(ref selection, null)?.Dispose();
                }
                finally { Interlocked.Exchange(ref reservation, null)?.Dispose(); }
            }
        }
    }
}
