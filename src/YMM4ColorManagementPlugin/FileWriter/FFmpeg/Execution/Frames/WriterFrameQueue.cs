using System.Collections.Concurrent;

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.Execution.Frames
{
    /// <summary>入力順に GPU へ渡し、未回収の面があれば後続の入力を待たずに先頭から回収します。</summary>
    internal sealed class WriterFrameQueue<T>(int depth) : IDisposable where T : class, IDisposable
    {
        internal readonly record struct Item(T Frame, long Sequence, long RepeatCount);

        private readonly BlockingCollection<Item> pending = [with(depth)];
        private readonly Queue<Item> submitted = new(depth);

        internal void Add(Item item, CancellationToken token) => pending.Add(item, token);
        internal void Complete() => pending.CompleteAdding();

        internal void ProcessDirect(Action<T, long, long, CancellationToken> encode, CancellationToken token)
        {
            foreach (var item in pending.GetConsumingEnumerable(token))
            {
                using (item.Frame)
                {
                    encode(item.Frame, item.Sequence, item.RepeatCount, token);
                }
            }
        }

        internal void Process(Action<T, long> submit, Func<Item, PackedFrame> read, Action<PackedFrame> publish,
            CancellationToken token)
        {
            while (true)
            {
                // 空きがある間だけ連続投入する。入力が途切れた場合も最後の 1 枚をここで回収する。
                while (submitted.Count < depth && pending.TryTake(out var item,
                    submitted.Count == 0 ? Timeout.Infinite : 0, token))
                {
                    try
                    {
                        submit(item.Frame, item.Sequence);
                    }
                    catch
                    {
                        // 投入後の失敗では経路側が先に入力面を隔離する。未投入ならここで返す。
                        item.Frame.Dispose();
                        throw;
                    }

                    submitted.Enqueue(item);
                }

                if (!submitted.TryPeek(out var oldest))
                {
                    return;
                }

                var packed = read(oldest);
                submitted.Dequeue().Frame.Dispose();
                publish(packed);
            }
        }

        internal void Retire(Action<T> quarantine, Action<long, CancellationToken>? discard = null,
            CancellationToken completionToken = default)
        {
            Complete();
            List<Exception>? errors = null;
            // 読み戻し用の配列が送信側で止まっていても、完了点だけを投入順に確認できる。
            while (discard is not null && submitted.TryPeek(out var oldest))
            {
                try
                {
                    discard(oldest.Sequence, completionToken);
                    submitted.Dequeue().Frame.Dispose();
                }
                catch (Exception error)
                {
                    // 同じキューの完了を証明できなくなった。先頭を含む未回収分を隔離する。
                    (errors ??= []).Add(error);
                    break;
                }
            }

            while (submitted.TryDequeue(out var item))
            {
                try
                {
                    quarantine(item.Frame);
                }
                catch (Exception error)
                {
                    (errors ??= []).Add(error);
                }
            }

            while (pending.TryTake(out var waiting))
            {
                try
                {
                    waiting.Frame.Dispose();
                }
                catch (Exception error)
                {
                    (errors ??= []).Add(error);
                }
            }

            if (errors is not null)
            {
                throw new AggregateException("Writer frame retirement failed.", errors);
            }
        }

        public void Dispose() => pending.Dispose();
    }
}
