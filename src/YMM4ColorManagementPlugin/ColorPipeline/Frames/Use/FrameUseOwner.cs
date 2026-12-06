using YMM4ColorManagementPlugin.PluginApi.Bindings;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.ColorPipeline.Frames.Use
{
    /// <summary>利用側の CPU 寿命を管理します。GPU 完了、資源の隔離、プールへの返却は描画側が担当します。
    /// Seal は、発行状態や別途保持したリースに関係なく、ファクトリーが持つ最初の参照を閉じます。</summary>
    internal sealed class FrameUseOwner : IFrameUseOwner
    {
        private static readonly object emergencyGate = new();
        private static FrameUseOwner? emergencyHead;
        private FrameUseOwner? emergencyNext;
        private bool emergencyRetained;
        private readonly object gate = new();
        private readonly FrameRetirementNotifications notifications;
        private int references = 1, readers, holds;
        private bool sealedOwner;
        private FrameUseState state;
        internal FrameUseOwner(FrameStamp frame, ExecutionContextStamp context, Action retired,
            Action<CompletionUnknownReason> unknown, IRetirementHandoff handoff)
        {
            if (!frame.IsValid || !context.IsValid)
            {
                throw new ArgumentException("Invalid frame use identity.");
            }

            Frame = frame;
            Context = context;
            notifications = new(retired, unknown, handoff);
        }
        public FrameStamp Frame
        {
            get;
        }
        public ExecutionContextStamp Context
        {
            get;
        }
        public FrameUseState State
        {
            get
            {
                lock (gate)
                {
                    return state;
                }
            }
        }
        public bool IsReadTicketOpen(IFrameReadTicket ticket)
        {
            lock (gate)
            {
                return state == FrameUseState.Published && ticket is Reader reader && reader.IsOpenFor(this);
            }
        }
        public bool IsUpdateHoldOpen(IFrameUpdateHold hold)
        {
            lock (gate)
            {
                return state is FrameUseState.UpdateOpen or FrameUseState.Published
                && hold is UpdateHold update && update.IsOpenFor(this);
            }
        }
        public IDisposable Retain()
        {
            var reference = new Reference(this);
            lock (gate)
            {
                if (references == 0 || state is FrameUseState.Retiring or FrameUseState.Retired or FrameUseState.Abandoned)
                {
                    throw new ObjectDisposedException(nameof(FrameUseOwner));
                }

                references = checked(references + 1);
            }
            return reference;
        }
        public void Publish()
        {
            lock (gate)
            {
                if (state == FrameUseState.Published)
                {
                    return;
                }

                if (state != FrameUseState.UpdateOpen || references == 0)
                {
                    throw new InvalidOperationException("Frame publication is closed.");
                }

                state = FrameUseState.Published;
            }
        }
        public void Revoke()
        {
            lock (gate)
            {
                if (readers != 0)
                {
                    throw new InvalidOperationException("Frame CPU readers are still open.");
                }

                if (state is FrameUseState.Retiring or FrameUseState.Retired or FrameUseState.Abandoned)
                {
                    return;
                }

                state = FrameUseState.Revoked;
            }
        }
        public void Seal()
        {
            lock (gate)
            {
                if (sealedOwner)
                {
                    return;
                }

                sealedOwner = true;
                references--;
            }
            TryRetire();
        }
        public bool TryBeginRead(FrameStamp exactFrame, ExecutionContextStamp exactContext, out IFrameReadTicket? ticket)
        {
            lock (gate)
            {
                ticket = null;
                if (state != FrameUseState.Published || references == 0 || Frame != exactFrame || Context != exactContext)
                {
                    return false;
                }

                var acquired = new Reader(this);
                readers = checked(readers + 1);
                ticket = acquired;
                return true;
            }
        }
        public bool TryHoldUpdate(FrameStamp exactFrame, ExecutionContextStamp exactContext, out IFrameUpdateHold? hold)
        {
            lock (gate)
            {
                hold = null;
                if (state != FrameUseState.UpdateOpen || references == 0 || Frame != exactFrame || Context != exactContext)
                {
                    return false;
                }

                var acquired = new UpdateHold(this);
                holds = checked(holds + 1);
                hold = acquired;
                return true;
            }
        }
        public void Abandon(CompletionUnknownReason reason)
        {
            if (!Enum.IsDefined(reason))
            {
                throw new ArgumentOutOfRangeException(nameof(reason));
            }

            lock (gate)
            {
                if (state is FrameUseState.Abandoned or FrameUseState.Retired)
                {
                    return;
                }

                state = FrameUseState.Abandoned;
            }
            NotifyUnknown(reason);
        }
        private void NotifyUnknown(CompletionUnknownReason reason)
        {
            try
            {
                notifications.NotifyUnknown(reason);
            }
            catch { RetainEmergency(); throw; }
        }
        private void ReleaseReference()
        {
            lock (gate)
            {
                references--;
            }

            TryRetire();
        }
        private void ReleaseHold()
        {
            lock (gate)
            {
                holds--;
            }

            TryRetire();
        }
        private void TryRetire()
        {
            lock (gate)
            {
                if (references != 0 || readers != 0 || holds != 0 || state is FrameUseState.Retiring or FrameUseState.Retired or FrameUseState.Abandoned)
                {
                    return;
                }

                state = FrameUseState.Retiring;
            }
            try
            {
                notifications.NotifyRetired();
                lock (gate)
                {
                    if (state == FrameUseState.Retiring)
                    {
                        state = FrameUseState.Retired;
                    }
                }
            }
            catch
            {
                lock (gate)
                {
                    state = FrameUseState.Abandoned;
                }

                RetainEmergency();
                throw;
            }
        }
        private void RetainEmergency()
        {
            lock (emergencyGate)
            {
                if (emergencyRetained)
                {
                    return;
                }

                emergencyNext = emergencyHead;
                emergencyHead = this;
                emergencyRetained = true;
            }
        }
        private sealed class Reference(FrameUseOwner owner) : IDisposable
        {
            private FrameUseOwner? held = owner;
            public void Dispose() => Interlocked.Exchange(ref held, null)?.ReleaseReference();
        }
        private sealed class Reader(FrameUseOwner owner) : IFrameReadTicket
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private bool closed;
            public FrameStamp Frame => owner.Frame;
            public ExecutionContextStamp Context => owner.Context;
            internal bool IsOpenFor(FrameUseOwner exact) => ReferenceEquals(owner, exact) && !closed && thread == Environment.CurrentManagedThreadId;
            public void Dispose()
            {
                bool wrongThread, notify = false;
                lock (owner.gate)
                {
                    if (closed)
                    {
                        return;
                    }

                    wrongThread = thread != Environment.CurrentManagedThreadId;
                    if (!wrongThread)
                    {
                        closed = true;
                        owner.readers--;
                    }
                    else if (owner.state is not (FrameUseState.Abandoned or FrameUseState.Retired))
                    {
                        // まだ開いている読取りの判定と同じロック内で、受け付けを失敗状態にする。
                        // 通知を始める前に、取得元のスレッドが通常の終了処理へ進むのを防ぐ。
                        owner.state = FrameUseState.Abandoned;
                        notify = true;
                    }
                }
                if (notify)
                {
                    owner.NotifyUnknown(CompletionUnknownReason.CompletionUnknown);
                }
                else
                {
                    owner.TryRetire();
                }
            }
        }
        private sealed class UpdateHold : IFrameUpdateHold
        {
            private FrameUseOwner? held;
            internal UpdateHold(FrameUseOwner owner)
            {
                held = owner;
                Frame = owner.Frame;
                Context = owner.Context;
            }
            public FrameStamp Frame
            {
                get;
            }
            public ExecutionContextStamp Context
            {
                get;
            }
            internal bool IsOpenFor(FrameUseOwner exact) => ReferenceEquals(Volatile.Read(ref held), exact);
            public void Dispose() => Interlocked.Exchange(ref held, null)?.ReleaseHold();
        }
    }
}
