using System.Collections.Concurrent;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Updates
{
    // 一つのプレビュールートが、項目の処理担当と入れ子のタイムラインにこのバッチを共有する。
    // ホストは観測を成功したルート Update に結び付ける。
    // 複数の入力を観測先ごとに集約し、確定した表示用の値だけを通知する。
    internal sealed class EffectPreviewInputBatch(long placementRevision, FrameStamp frame)
    {
        private ConcurrentDictionary<IColorEffectPreviewInputObserver, ConcurrentQueue<VideoEffectPreviewInput>>? observed;
        internal bool HasInputs => observed is not null;

        internal void Record(IColorEffectPreviewInputObserver observer, VideoEffectPreviewInput input)
            => LazyInitializer.EnsureInitialized(ref observed, static () => new(ReferenceEqualityComparer.Instance))
                .GetOrAdd(observer, static _ => new()).Enqueue(input);

        internal sealed class PublishedInputs
        {
            private WeakReference<IColorEffectPreviewInputObserver>[] previous = [];
            private long latestUpdate = -1;

            internal void Publish(EffectPreviewInputBatch update)
            {
                // 同じネイティブルートの範囲に限定し、終了処理を順に行う。
                // 遅れて到着した結果で、新しいフレームの観測値を上書きしない。
                if (update.Frame.UpdateSequence <= latestUpdate)
                {
                    return;
                }

                latestUpdate = update.Frame.UpdateSequence;
                var current = update.observed;
                var preceding = previous;
                previous = current is null ? [] : current.Keys
                    .Select(static observer => new WeakReference<IColorEffectPreviewInputObserver>(observer)).ToArray();
                List<Exception>? errors = null;
                foreach (var reference in preceding)
                {
                    if (reference.TryGetTarget(out var observer) && current?.ContainsKey(observer) != true)
                    {
                        Notify(observer, null);
                    }
                }

                if (current is not null)
                {
                    foreach (var (observer, entries) in current)
                    {
                        Notify(observer, entries.ToArray());
                    }
                }

                if (errors is not null)
                {
                    throw new AggregateException("Preview effect observers failed.", errors);
                }

                void Notify(IColorEffectPreviewInputObserver observer, VideoEffectPreviewInput[]? inputs)
                {
                    try
                    {
                        var stamp = update.Frame;
                        var preview = new ColorEffectPreviewFrame(new(stamp.Root.HostGeneration, stamp.Root.LocalId), stamp.UpdateSequence);
                        observer.OnPreviewInputs(preview, update.PlacementRevision,
                            inputs is null ? null : ColorEffectObservation.Preview(inputs));
                    }
                    catch (Exception error) { (errors ??= []).Add(error); }
                }
            }
        }

        private FrameStamp Frame => frame;
        private long PlacementRevision => placementRevision;
    }
}
