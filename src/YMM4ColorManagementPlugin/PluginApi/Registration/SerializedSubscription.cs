namespace YMM4ColorManagementPlugin.PluginApi.Registration
{
    internal sealed class SerializedSubscription<T>(Action<T> observer, Action<SerializedSubscription<T>> remove) : IDisposable
    {
        private readonly object gate = new();
        private readonly Queue<(T Value, long Version)> pending = [];
        private bool delivering;
        private bool disposed;
        private int deliveryThread;
        private long lastVersion = -1;
        internal void Publish(T value, long version)
        {
            lock (gate)
            {
                if (disposed || version < lastVersion)
                {
                    return;
                }

                pending.Enqueue((value, version));
                if (delivering)
                {
                    return;
                }

                delivering = true;
                deliveryThread = Environment.CurrentManagedThreadId;
            }
            while (true)
            {
                (T Value, long Version) next;
                lock (gate)
                {
                    if (disposed || pending.Count == 0)
                    {
                        pending.Clear();
                        delivering = false;
                        deliveryThread = 0;
                        Monitor.PulseAll(gate);
                        return;
                    }
                    next = pending.Dequeue();
                    if (next.Version < lastVersion)
                    {
                        continue;
                    }

                    lastVersion = next.Version;
                }
                try
                {
                    observer(next.Value);
                }
                catch
                {
                    // 失敗した監視先だけを登録から外し、ほかの監視先にはこのスナップショットを届ける。
                    lock (gate)
                    {
                        disposed = true;
                        pending.Clear();
                    }
                    remove(this);
                }
            }
        }
        public void Dispose()
        {
            bool self;
            lock (gate)
            {
                disposed = true;
                pending.Clear();
                self = delivering && deliveryThread == Environment.CurrentManagedThreadId;
            }
            remove(this);
            if (self)
            {
                return;
            }

            lock (gate)
            {
                while (delivering)
                {
                    Monitor.Wait(gate);
                }
            }
        }
    }
}
