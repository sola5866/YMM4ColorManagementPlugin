using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;

namespace YMM4ColorManagementPlugin.Integration.Composition.Timeline.Graphs
{
    // 入力から消費者の順に登録し、最後の借用が返った区間を逆順に解放する。
    internal sealed class NativeWorkingGraphResources : IDirectXFrameNativeStorage
    {
        private static readonly System.Collections.Concurrent.ConcurrentBag<Segment> quarantine = new();
        internal static Action<IDisposable>? AddedForTests;
        internal static Action<IDisposable>? BeforeReturnForTests;
        internal static Action<IDisposable>? ReturnedForTests;

        private readonly object gate = new();
        private Segment tail;
        private bool closed;

        internal NativeWorkingGraphResources() : this(new Segment(null))
        {
        }

        private NativeWorkingGraphResources(Segment tail)
        {
            this.tail = tail;
        }

        internal NativeWorkingGraphResources Retain()
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                tail.Retain();
                return new(tail);
            }
        }

        internal void Add(IDisposable owned)
        {
            ArgumentNullException.ThrowIfNull(owned);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                if (!tail.TryAppend(owned))
                {
                    // 先に公開した借用の範囲を変えず、追加分だけが前の区間を所有する。
                    tail = new(tail);
                    tail.TryAppend(owned);
                }
            }
        }

        public void Dispose() => Close(isolate: false);

        public void Isolate() => Close(isolate: true);

        private void Close(bool isolate)
        {
            Segment returned;
            lock (gate)
            {
                if (closed)
                {
                    return;
                }

                closed = true;
                returned = tail;
            }

            if (isolate)
            {
                // 返却権を隔離先に移す。別の借用が返ってもこの依存は再貸出されない。
                quarantine.Add(returned);
                return;
            }

            returned.Return();
        }

        internal static IReadOnlyList<IDisposable> GetQuarantinedResourcesForTests()
            => quarantine.SelectMany(segment => segment.GetResourcesForTests()).Distinct<IDisposable>(ReferenceEqualityComparer.Instance).ToArray();

        private sealed class Segment(Segment? previous)
        {
            private readonly List<IDisposable> entries = [];
            private int references = 1;

            internal void Retain()
            {
                lock (entries)
                {
                    checked { references++; }
                }
            }

            internal bool TryAppend(IDisposable owned)
            {
                lock (entries)
                {
                    if (references != 1)
                    {
                        return false;
                    }

                    entries.Add(owned);
                    AddedForTests?.Invoke(owned);
                    return true;
                }
            }

            internal void Return()
            {
                for (var segment = this; segment is not null; segment = segment.Previous)
                {
                    if (!segment.Release())
                    {
                        return;
                    }

                    try
                    {
                        segment.ReturnEntries();
                    }
                    catch
                    {
                        // 返却に成功した分だけを除き、失敗点と前の全区間を隔離する。
                        quarantine.Add(segment);
                        throw;
                    }
                }
            }

            private Segment? Previous { get; } = previous;

            private bool Release()
            {
                lock (entries)
                {
                    return --references == 0;
                }
            }

            private void ReturnEntries()
            {
                while (entries.Count != 0)
                {
                    var entry = entries[^1];
                    BeforeReturnForTests?.Invoke(entry);
                    entry.Dispose();
                    entries.RemoveAt(entries.Count - 1);
                    ReturnedForTests?.Invoke(entry);
                }
            }

            internal IEnumerable<IDisposable> GetResourcesForTests()
            {
                for (var segment = this; segment is not null; segment = segment.Previous)
                {
                    foreach (var entry in segment.entries)
                    {
                        yield return entry;
                        if (entry is NativeWorkingGraphResources child)
                        {
                            foreach (var dependency in child.tail.GetResourcesForTests())
                            {
                                yield return dependency;
                            }
                        }
                    }
                }
            }
        }
    }
}
