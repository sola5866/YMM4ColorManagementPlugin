namespace YMM4ColorManagementPlugin.ColorPipeline.Input.Sessions.Image
{
    /// <summary>一つの中核の寿命における CPU 更新の受け付けです。確定と終了を同じロックで調停します。
    /// 更新をすべて終えても、GPU の完了とネイティブ資源の使用終了は別途確認します。</summary>
    internal sealed class ImageInputAdmission(Func<bool> participationEnabled)
    {
        private readonly object gate = new();
        private readonly Func<bool> participationEnabled = participationEnabled ?? throw new ArgumentNullException(nameof(participationEnabled));
        private bool active;
        private int updates;
        internal void Open()
        {
            lock (gate)
            {
                if (updates != 0)
                {
                    throw new InvalidOperationException("Image updates have not drained.");
                }

                active = true;
            }
        }
        internal bool IsActive
        {
            get
            {
                lock (gate)
                {
                    return active && participationEnabled() && active;
                }
            }
        }
        internal sealed class Lease(ImageInputAdmission owner) : IDisposable
        {
            internal readonly ImageInputAdmission Owner = owner;
            internal bool Released;
            internal bool IsCurrent
            {
                get
                {
                    lock (Owner.gate)
                    {
                        return !Released;
                    }
                }
            }
            public void Dispose()
            {
                lock (Owner.gate)
                {
                    if (Released)
                    {
                        return;
                    }

                    Released = true;
                    --Owner.updates;
                    Monitor.PulseAll(Owner.gate);
                }
            }
        }
        internal Lease? TryEnter()
        {
            lock (gate)
            {
                if (!active || !participationEnabled() || !active)
                {
                    return null;
                }

                updates = checked(updates + 1);
                return new(this);
            }
        }
        internal bool TryCommit(Lease? lease, Func<bool> commit)
        {
            ArgumentNullException.ThrowIfNull(commit);
            lock (gate)
            {
                return active && lease is { Released: false } && ReferenceEquals(lease.Owner, this)
                && participationEnabled() && active && !lease.Released && commit();
            }
        }
        internal void CloseAndDrain(TimeSpan timeout)
        {
            if (timeout < TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }

            lock (gate)
            {
                active = false;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                while (updates != 0)
                {
                    var remaining = timeout - System.Diagnostics.Stopwatch.GetElapsedTime(start);
                    if (remaining <= TimeSpan.Zero || !Monitor.Wait(gate, remaining))
                    {
                        throw new InvalidOperationException("Image updates are still running; input hooks must remain installed.");
                    }
                }
            }
        }
    }
}
