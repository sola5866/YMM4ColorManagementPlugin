using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Registration
{
    internal sealed partial class ParticipantRegistry
    {
        private IColorManagementHost? host;
        private HostDescriptor? hostDescriptor;
        private HostRegistration? pendingHost;
        private HostRegistration? activeHost;
        private long hostGeneration;

        public HostRegistration BeginHostRegistration(IColorManagementHost candidate, bool noUntrackedProcessorCanExist)
            => BeginHostRegistration(candidate, noUntrackedProcessorCanExist, scoped: false);

        // ネイティブホストは、自分が処理器を所有しているグラフだけを受理する。すでに発行した単体動作用の許可は
        // 元のモードを維持し、公開によって昇格することはない。
        internal HostRegistration BeginScopedHostRegistration(IColorManagementHost candidate)
            => BeginHostRegistration(candidate, false, scoped: true);

        private HostRegistration BeginHostRegistration(IColorManagementHost candidate, bool noUntrackedProcessorCanExist, bool scoped)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            PluginApiContract.RequireCompatibleAssembly(candidate.GetType());
            var descriptor = candidate.Descriptor ?? throw new ArgumentException("host-descriptor-required");
            if (descriptor.CanonicalContractId != PluginApiContract.CanonicalContractId)
            {
                throw new NotSupportedException("host-contract-incompatible");
            }

            lock (gate)
            {
                if (closing || host is not null || pendingHost is not null)
                {
                    throw new InvalidOperationException("host-registration-unavailable");
                }

                if (!scoped && (!noUntrackedProcessorCanExist || standaloneProcessors != 0))
                {
                    effectAvailability = EffectHostAvailability.RestartRequired;
                    throw new NotSupportedException("untracked-processors-require-restart");
                }
                if (effectAvailability != EffectHostAvailability.Absent)
                {
                    throw new InvalidOperationException("effect-host-startup-not-safe");
                }

                effectAvailability = EffectHostAvailability.ActivationPending;
                var registration = new HostRegistration(this, candidate, descriptor);
                pendingHost = registration;
                return registration;
            }
        }
        private bool Commit(HostRegistration registration)
        {
            ParticipantSnapshot snapshot;
            SerializedSubscription<ParticipantSnapshot>[] listeners;
            lock (gate)
            {
                if (closing || registration.IsDisposed || !ReferenceEquals(pendingHost, registration) || host is not null)
                {
                    return false;
                }

                pendingHost = null;
                activeHost = registration;
                host = registration.Host;
                hostDescriptor = registration.Descriptor;
                registration.Committed = true;
                effectAvailability = EffectHostAvailability.Active;
                hostGeneration = checked(hostGeneration + 1);
                snapshotGeneration = checked(snapshotGeneration + 1);
                snapshot = SnapshotLocked();
                listeners = observers.ToArray();
            }
            Publish(listeners, snapshot);
            return registration.IsCurrent;
        }
        private void Release(HostRegistration registration, bool cleanupProven)
        {
            ParticipantSnapshot? snapshot = null;
            SerializedSubscription<ParticipantSnapshot>[] listeners = [];
            lock (gate)
            {
                if (ReferenceEquals(pendingHost, registration))
                {
                    pendingHost = null;
                    effectAvailability = cleanupProven && !closing ? EffectHostAvailability.Absent : EffectHostAvailability.RestartRequired;
                    return;
                }
                if (!ReferenceEquals(activeHost, registration))
                {
                    return;
                }

                activeHost = null;
                host = null;
                hostDescriptor = null;
                effectAvailability = cleanupProven && !closing ? EffectHostAvailability.Absent : EffectHostAvailability.Faulted;
                hostGeneration = checked(hostGeneration + 1);
                snapshotGeneration = checked(snapshotGeneration + 1);
                snapshot = SnapshotLocked();
                listeners = observers.ToArray();
            }
            Publish(listeners, snapshot);
            lock (gate)
            {
                registration.TryCompleteClosure();
            }
        }
        public sealed class HostRegistration : IDisposable
        {
            private readonly ParticipantRegistry owner;
            private int disposed;
            private readonly TaskCompletionSource closure = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Borrows;
            internal bool Committed;
            internal bool WasCommitted
            {
                get
                {
                    lock (owner.gate)
                    {
                        return Committed;
                    }
                }
            }
            internal HostRegistration(ParticipantRegistry owner, IColorManagementHost host, HostDescriptor descriptor)
            {
                this.owner = owner;
                Host = host;
                Descriptor = descriptor;
            }
            internal IColorManagementHost Host
            {
                get;
            }
            internal HostDescriptor Descriptor
            {
                get;
            }
            internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
            internal void TryCompleteClosure()
            {
                if (IsDisposed && Borrows == 0)
                {
                    closure.TrySetResult();
                }
            }
            /// <summary>登録の解放後、CPU 側の紐付けがなくなったことを示す受動的な証明です。GPU 完了は別に確認します。</summary>
            public Task CpuClosure => closure.Task;
            public bool IsCurrent
            {
                get
                {
                    lock (owner.gate)
                    {
                        return !IsDisposed && !owner.closing && ReferenceEquals(owner.activeHost, this);
                    }
                }
            }
            public bool Commit() => !IsDisposed && owner.Commit(this);
            public void Dispose()
            {
                bool committed;
                lock (owner.gate)
                {
                    committed = ReferenceEquals(owner.activeHost, this);
                }

                Close(committed);
            }
            public void Abort(bool rollbackProven) => Close(rollbackProven);
            public void Revoke(bool cleanupProven) => Close(cleanupProven);
            private void Close(bool cleanupProven)
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    try
                    {
                        owner.Release(this, cleanupProven);
                    }
                    finally
                    {
                        lock (owner.gate)
                        {
                            TryCompleteClosure();
                        }
                    }
                }
            }
        }
    }
}
